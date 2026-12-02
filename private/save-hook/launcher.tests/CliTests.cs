using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using HwpSaveHook.Launcher;
using HwpSaveHook.Launcher.Discovery;
using HwpSaveHook.Launcher.Execution;
using HwpSaveHook.Launcher.Inspection;
using HwpSaveHook.Launcher.Platform;
using HwpSaveHook.Launcher.Update;

namespace HwpSaveHook.Launcher.Tests;

/// <summary>CLI 진단·업데이트 키 생성과 서명 (원본 Program.cs 432-594에서 분리).</summary>
internal static class CliTests
{
    public static async Task RunAsync(TestHarness h, string dotnet, string cli)
    {
            async Task<(int Code, string Output, string Error)> RunCliEnv(IDictionary<string, string?>? env, params string[] arguments)
            {
                var start = new ProcessStartInfo(dotnet)
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                if (env is not null)
                {
                    foreach ((string key, string? value) in env)
                    {
                        if (value is null) start.Environment.Remove(key);
                        else start.Environment[key] = value;
                    }
                }
                foreach (string arg in new[] { cli }.Concat(arguments)) start.ArgumentList.Add(arg);
                using Process child = Process.Start(start)!;
                Task<string> output = child.StandardOutput.ReadToEndAsync();
                Task<string> error = child.StandardError.ReadToEndAsync();
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                try { await child.WaitForExitAsync(deadline.Token); }
                catch (OperationCanceledException)
                {
                    if (!child.HasExited) child.Kill(entireProcessTree: true);
                    throw;
                }
                return (child.ExitCode, await output, await error);
            }

            Task<(int Code, string Output, string Error)> RunCli(params string[] arguments) =>
                RunCliEnv(null, arguments);

            Task<(int Code, string Output, string Error)> RunPlan(params string[] arguments) =>
                RunCli(new[] { "plan" }.Concat(arguments).ToArray());

            foreach (string[] input in new[] { new[] { "--profiler", "" }, new[] { "--profiler", " " },
                         new[] { "--profiler" }, new[] { "--profiler", "--force-no-hook" } })
            {
                var invalid = await RunPlan(input);
                h.Check($"CLI: rejects missing value ({string.Join(",", input)})",
                    invalid.Code == 2 && invalid.Error.Contains("Missing value") && !invalid.Error.Contains("Unhandled exception"));
            }
            var invalidHash = await RunPlan("--expected-sha256", "abc");
            h.Check("CLI: rejects invalid SHA-256", invalidHash.Code == 2);
            string dir = h.NewTempDir();
            try
            {
                string executable = Path.Combine(dir, "Hwp.exe");
                File.Copy(Environment.ProcessPath!, executable);
                var missing = await RunPlan("--hwp", executable, "--profiler", Path.Combine(dir, "missing.dll"));
                h.Check("CLI: well-formed missing DLL has a structured plan",
                    missing.Code == 0 && missing.Output.Contains("profiler-missing"));

                string other = Path.Combine(dir, "다른 설치", "Hwp.exe");
                Directory.CreateDirectory(Path.GetDirectoryName(other)!);
                File.Copy(Environment.ProcessPath!, other);
                var ambiguous = await RunCli("inspect", "--hwp", dir);
                h.Check("CLI: an ambiguous folder requires a specific executable",
                    ambiguous.Code == 2 && !ambiguous.Error.Contains("Unhandled exception"));

                string fakeHwpx = Path.Combine(dir, "invalid.hwpx");
                string rejected = Path.Combine(dir, "rejected.hwp");
                File.WriteAllText(fakeHwpx, "not a ZIP package");
                var badExport = await RunCli("export-hwp", fakeHwpx, rejected);
                h.Check("CLI: invalid HWPX fails without creating an output file",
                    badExport.Code == 1 && !File.Exists(rejected) && !badExport.Error.Contains("Unhandled exception"));
            }
            finally
            {
                try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
            }

            // --- 업데이터: 키 생성과 서명 (릴리스 파이프라인 경로, 기존 무커버리지) ---
            string keyEnv = "HWP_SAVEHOOK_TEST_" + Guid.NewGuid().ToString("N");
            string keyDir = h.NewTempDir();
            try
            {
                string keyFile = Path.Combine(keyDir, "test-private-key.txt");
                var keygen = await RunCli("update-keygen", "--private-key-out", keyFile);
                h.Check("update-keygen: creates a new key file",
                    keygen.Code == 0 && File.Exists(keyFile) && keygen.Output.Trim().Length == 88);
                var keygenAgain = await RunCli("update-keygen", "--private-key-out", keyFile);
                h.Check("update-keygen: refuses to overwrite an existing key", keygenAgain.Code == 2);
                string sharedKey = Path.Combine(keyDir, "concurrent-key.txt");
                var concurrent = await Task.WhenAll(RunCli("update-keygen", "--private-key-out", sharedKey),
                    RunCli("update-keygen", "--private-key-out", sharedKey));
                using (ECDsa persisted = ECDsa.Create())
                {
                    persisted.ImportPkcs8PrivateKey(Convert.FromBase64String(File.ReadAllText(sharedKey)), out _);
                    ECParameters publicKey = persisted.ExportParameters(false);
                    string actual = Convert.ToBase64String([.. publicKey.Q.X!, .. publicKey.Q.Y!]);
                    h.Check("update-keygen: concurrent calls have one exclusive writer",
                        concurrent.Count(result => result.Code == 0 && result.Output.Trim() == actual) == 1 &&
                        concurrent.Count(result => result.Code == 2) == 1);
                }
                bool usableKey = false;
                try
                {
                    using ECDsa probe = ECDsa.Create();
                    probe.ImportPkcs8PrivateKey(Convert.FromBase64String(File.ReadAllText(keyFile).Trim()), out _);
                    usableKey = true;
                }
                catch { }
                h.Check("update-keygen: the file is a usable PKCS#8 key", usableKey);

                string artifact = Path.Combine(keyDir, "package.zip");
                File.WriteAllBytes(artifact, [0x50, 0x4B, 0x03, 0x04, 0x00]);
                string manifest = Path.Combine(keyDir, "latest.json");
                var key = new Dictionary<string, string?> { [keyEnv] = File.ReadAllText(keyFile).Trim() };
                var signed = await RunCliEnv(key, "update-sign", "--version", "9.0.0", "--artifact", artifact,
                    "--url", "https://example.invalid/a.zip", "--out", manifest,
                    "--private-key-env", keyEnv, "--expires-in-days", "30");
                h.Check("update-sign: signs an artifact manifest",
                    signed.Code == 0 && File.Exists(manifest));
                h.Check("update-sign: the manifest verifies against the keygen key",
                    UpdateManifestVerifier.Verify(File.ReadAllText(manifest), keygen.Output.Trim(), new Version(1, 0, 0)) is not null);
                h.Check("update-verify: the release gate accepts the matching signature and ZIP",
                    h.Try(() => UpdateInstaller.VerifyRelease(manifest, artifact, new Version(9, 0, 0), keygen.Output.Trim())));
                h.Check("update-verify: the release gate rejects a different version",
                    !h.Try(() => UpdateInstaller.VerifyRelease(manifest, artifact, new Version(9, 0, 1), keygen.Output.Trim())));
                var mismatchedProductKey = await RunCli("update-verify", "--version", "9.0.0", "--artifact", artifact,
                    "--manifest", manifest);
                h.Check("update-verify: the CLI uses the embedded product key", mismatchedProductKey.Code == 2);
                string changedArchive = Path.Combine(keyDir, "changed.zip");
                File.WriteAllBytes(changedArchive, [0x50, 0x4B, 0x03, 0x04, 0xFF]);
                h.Check("update-verify: the release gate rejects a changed ZIP of equal length",
                    !h.Try(() => UpdateInstaller.VerifyRelease(manifest, changedArchive, new Version(9, 0, 0), keygen.Output.Trim())));

                var missingKey = await RunCli("update-sign", "--version", "9.0.0", "--artifact", artifact,
                    "--url", "https://example.invalid/a.zip", "--out", manifest + ".2",
                    "--private-key-env", keyEnv);
                h.Check("update-sign: missing key is rejected", missingKey.Code == 2);
                var httpUrl = await RunCliEnv(key, "update-sign", "--version", "9.0.0", "--artifact", artifact,
                    "--url", "http://example.invalid/a.zip", "--out", manifest + ".3",
                    "--private-key-env", keyEnv);
                h.Check("update-sign: non-HTTPS artifact URL is rejected", httpUrl.Code == 2);
                var badVersion = await RunCliEnv(key, "update-sign", "--version", "nine", "--artifact", artifact,
                    "--url", "https://example.invalid/a.zip", "--out", manifest + ".4",
                    "--private-key-env", keyEnv);
                h.Check("update-sign: bad version is rejected", badVersion.Code == 2);
                var badUrl = await RunCli("update-sign", "--version", "9.0.0", "--artifact", artifact,
                    "--url", "https://", "--out", manifest + ".5", "--private-key-env", keyEnv);
                h.Check("update-sign: malformed HTTPS URL is rejected before reading a key",
                    badUrl.Code == 2 && !badUrl.Error.Contains(keyEnv) && !File.Exists(manifest + ".5"));
                foreach (long size in new[] { 0L, UpdateManifestVerifier.MaxArtifactBytes + 1 })
                {
                    string invalidArchive = Path.Combine(keyDir, $"invalid-{size}.zip");
                    string rejectedManifest = manifest + $".{size}";
                    using (var invalid = File.Create(invalidArchive)) invalid.SetLength(size);
                    var rejected = await RunCli("update-sign", "--version", "9.0.0", "--artifact", invalidArchive,
                        "--url", "https://example.invalid/a.zip", "--out", rejectedManifest, "--private-key-env", keyEnv);
                    h.Check($"update-sign: rejects invalid ZIP length {size} before reading a key",
                        rejected.Code == 2 && !rejected.Error.Contains(keyEnv) && !File.Exists(rejectedManifest));
                }
            }
            finally
            {
                try { Directory.Delete(keyDir, recursive: true); } catch { /* best effort */ }
            }
    }
}
