using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using HwpSaveHook.Launcher;
using HwpSaveHook.Launcher.Discovery;
using HwpSaveHook.Launcher.Execution;
using HwpSaveHook.Launcher.Inspection;
using HwpSaveHook.Launcher.Platform;
using HwpSaveHook.Launcher.Update;

/// <summary>설치 목록·빌드 진단 명령. LauncherCli에서 분리.</summary>
internal static class InstallDiagnostics
{
        /// <summary>이 PC에서 찾은 한글 설치본을 모두 나열하고, 자동 선택될 설치본을 표시한다.</summary>
        internal static int ListInstallations()
        {
            try
            {
                var (output, count) = HwpInstallations.InspectWithTimeoutAsync(ReadInstallations, TimeSpan.FromSeconds(20))
                    .GetAwaiter().GetResult();
                WriteJson(output);
                return count == 0 ? 3 : 0;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException or TimeoutException
                                          or ArgumentException or InvalidDataException or NotSupportedException)
            {
                // 손상된 실행 파일의 파서 실패(ArgumentException 등)도 진단 코드로 반환한다.
                WriteJson(new JsonObject { ["status"] = "inspection-failed", ["error"] = error.Message });
                return 5;
            }
        }

        private static (JsonObject Output, int Count) ReadInstallations(CancellationToken token)
        {
            string? configuredPath = SaveHookSettings.ReadSelectedPathRaw();
            var all = HwpInstallations.FindAll(token);
            string? preferred = HwpInstallations.ChoosePreferred(all, token);
            string? configured = configuredPath is null ? null : HwpInstallations.TryValidateSavedPath(configuredPath, token);
            if (configured is not null && !all.Contains(configured, StringComparer.OrdinalIgnoreCase))
                all = all.Concat(new[] { configured }).ToArray();
            var items = new JsonArray();
            foreach (string path in all)
            {
                token.ThrowIfCancellationRequested();
                string? hash = SaveHookLauncher.TryHashFile(path);
                token.ThrowIfCancellationRequested();
                KnownHwpBuild? known = HwpBuildCatalog.Find(hash);
                HwpBuildInfo build = HwpBuildInspector.Inspect(path);
                items.Add(new JsonObject
                {
                    ["hwp"] = path,
                    ["selected"] = string.Equals(path, preferred, StringComparison.OrdinalIgnoreCase),
                    ["manuallySelected"] = string.Equals(path, configured, StringComparison.OrdinalIgnoreCase),
                    ["product"] = known?.Product ?? build.ProductName,
                    ["fileVersion"] = build.FileVersion,
                    ["verified"] = known is not null,
                    ["kind"] = build.Kind.ToString().ToLowerInvariant(),
                    ["compatible"] = build.HasCompatibleTarget,
                    ["reason"] = known is not null ? "build-hash-match" :
                        SaveHookLauncher.EvaluateStructure(build, hash, allowCompatible: false).Reason,
                    ["error"] = build.Error,
                });
            }
            var automation = new JsonObject();
            foreach (var (view, path) in HwpInstallations.GetAutomationServers())
            {
                token.ThrowIfCancellationRequested();
                automation[view.ToString()] = new JsonObject
                {
                    ["hwp"] = path,
                    ["exists"] = File.Exists(path),
                };
            }
            return (new JsonObject
            {
                ["count"] = all.Count,
                ["configuredPath"] = configuredPath,
                ["configuredPathUsable"] = configuredPath is null ? null : JsonValue.Create(configured is not null),
                ["installations"] = items,
                ["automation"] = automation,
            }, all.Count);
        }

        /// <summary>새 한글 빌드를 카탈로그에 추가할 때 필요한 값을 출력한다. 실행 파일은 읽기만 한다.</summary>
        internal static int Inspect(string? hwp)
        {
            JsonObject? output;
            try
            {
                output = HwpInstallations.InspectWithTimeoutAsync(token =>
                {
                    string? path = HwpInstallations.FindPreferred(hwp, token);
                    return path is null ? null : InspectBuild(path, token);
                })
                    .GetAwaiter().GetResult();
            }
            catch (TimeoutException error)
            {
                WriteJson(new JsonObject { ["status"] = "inspection-failed", ["error"] = error.Message });
                return 5;
            }
            catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException
                                          or NotSupportedException or SecurityException)
            {
                Console.Error.WriteLine(error.Message);
                return 2;
            }
            if (output is null)
            {
                WriteJson(new JsonObject { ["status"] = "hwp-not-found", ["note"] = "No readable Hwp.exe found. Pass --hwp PATH." });
                return 3;
            }

            WriteJson(output);
            return 0;
        }

        private static JsonObject InspectBuild(string path, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            string? hash = SaveHookLauncher.TryHashFile(path);
            token.ThrowIfCancellationRequested();
            HwpBuildInfo build = HwpBuildInspector.Inspect(path);
            KnownHwpBuild? known = HwpBuildCatalog.Find(hash);
            return new JsonObject
            {
                ["hwp"] = path,
                ["sha256"] = hash,
                ["fileVersion"] = build.FileVersion,
                ["product"] = known?.Product ?? build.ProductName,
                ["kind"] = build.Kind.ToString().ToLowerInvariant(),
                ["x86"] = build.IsX86,
                ["runtime"] = build.RuntimeVersion,
                ["mvid"] = build.Mvid?.ToString(),
                ["targetMethod"] = $"{HwpBuildInspector.TargetTypeNamespace}.{HwpBuildInspector.TargetTypeName}::{HwpBuildInspector.TargetMethodName}",
                ["targetToken"] = build.TargetToken is int targetToken ? $"0x{targetToken:X8}" : null,
                ["verified"] = known is not null,
                ["targetCalls"] = new JsonArray(build.TargetCalls.Select(call => (JsonNode?)JsonValue.Create(call)).ToArray()),
                ["targetSemanticsMatch"] = build.TargetSemanticsMatch,
                ["compatible"] = build.HasCompatibleTarget,
                ["error"] = build.Error,
            };
        }

        internal static JsonObject ToJson(IReadOnlyDictionary<string, string> map)
        {
            var node = new JsonObject();
            foreach ((string key, string value) in map)
            {
                node[key] = value;
            }

            return node;
        }

        internal static void WriteJson(JsonNode node) =>
            Console.WriteLine(node.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
}
