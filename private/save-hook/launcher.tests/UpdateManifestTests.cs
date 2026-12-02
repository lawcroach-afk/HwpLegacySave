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

/// <summary>업데이터 서명 매니페스트 (원본 Program.cs 1518-1560에서 분리).</summary>
internal static class UpdateManifestTests
{
    public static async Task RunAsync(TestHarness h)
    {
        // --- 업데이터: 서명 매니페스트 ---
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            ECParameters parameters = key.ExportParameters(false);
            string publicKey = Convert.ToBase64String([.. parameters.Q.X!, .. parameters.Q.Y!]);
            string sha = new string('a', 64);
            string Manifest(string version = "9.0.0", string url = "https://example.invalid/a.zip", string expires = "2099-01-01T00:00:00Z",
                long size = 100, string? signVersion = null)
            {
                byte[] payload = UpdateManifestVerifier.CanonicalPayload(signVersion ?? version, url, sha, size, expires);
                string signature = Convert.ToBase64String(key.SignData(payload, HashAlgorithmName.SHA256));
                return $"{{\"version\":\"{version}\",\"artifact_url\":\"{url}\",\"sha256\":\"{sha}\",\"size\":{size},\"expires_at\":\"{expires}\",\"signature\":\"{signature}\"}}";
            }

            var current = new Version(1, 2, 0);
            UpdateManifest ok = UpdateManifestVerifier.Verify(Manifest(), publicKey, current);
            h.Check("update: valid signed manifest is accepted", ok.Version == new Version(9, 0, 0) && ok.Size == 100);

            bool Rejects<T>(Func<UpdateManifest> verify) where T : Exception
            {
                try { verify(); return false; }
                catch (T) { return true; }
            }
            h.Check("update: tampered version fails the signature",
                Rejects<CryptographicException>(() => UpdateManifestVerifier.Verify(Manifest(version: "9.0.1", signVersion: "9.0.0"), publicKey, current)));
            h.Check("update: same version is not an update",
                Rejects<NoUpdateAvailableException>(() => UpdateManifestVerifier.Verify(Manifest(version: "1.2"), publicKey, current)));
            h.Check("update: expired manifest is rejected",
                Rejects<FormatException>(() => UpdateManifestVerifier.Verify(Manifest(expires: "2000-01-01T00:00:00Z"), publicKey, current)));
            h.Check("update: expired manifest throws the expiry subtype",
                Rejects<ManifestExpiredException>(() => UpdateManifestVerifier.Verify(Manifest(expires: "2000-01-01T00:00:00Z"), publicKey, current)));
            h.Check("update: HTTP artifact is rejected even when signed",
                Rejects<FormatException>(() => UpdateManifestVerifier.Verify(Manifest(url: "http://example.invalid/a.zip"), publicKey, current)));
            using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            ECParameters otherParameters = other.ExportParameters(false);
            h.Check("update: another key's public key rejects the manifest",
                Rejects<CryptographicException>(() => UpdateManifestVerifier.Verify(Manifest(),
                    Convert.ToBase64String([.. otherParameters.Q.X!, .. otherParameters.Q.Y!]), current)));
            h.Check("update: duplicate JSON keys are rejected",
                Rejects<FormatException>(() => UpdateManifestVerifier.Verify(
                    Manifest().Replace("{\"version\"", "{\"version\":\"9.9.9\",\"version\""), publicKey, current)));
            h.Check("update: shipped build carries an update public key", UpdateInstaller.IsConfigured);
        }

                await Task.CompletedTask;
    }
}
