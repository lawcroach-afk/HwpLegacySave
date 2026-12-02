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
/// <summary>릴리스용 업데이트 서명 도구. 개인키는 파일이나 환경변수로만 받고 저장소에 두지 않는다.</summary>
[SupportedOSPlatform("windows")]
internal static class UpdateCommands
{
    public static int Run(string command, string[] args)
    {
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int i = 0; i < args.Length; i++)
        {
            if (!args[i].StartsWith("--", StringComparison.Ordinal) || i + 1 == args.Length)
            {
                Console.Error.WriteLine($"Unknown or incomplete option: {args[i]}");
                return 2;
            }
            options[args[i]] = args[++i];
        }

        try
        {
            return command switch
            {
                "update-keygen" => KeyGen(options),
                "update-verify" => VerifyRelease(options),
                _ => Sign(options)
            };
        }
        catch (Exception error) when (error is ArgumentException or FormatException or IOException
                                      or UnauthorizedAccessException or CryptographicException or InvalidDataException or OverflowException)
        {
            Console.Error.WriteLine(error.Message);
            return 2;
        }
    }

    private static int KeyGen(Dictionary<string, string> options)
    {
        string output = Required(options, "--private-key-out");
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
        using (var file = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        using (var writer = new StreamWriter(file))
            writer.Write(Convert.ToBase64String(key.ExportPkcs8PrivateKey()));
        ECParameters parameters = key.ExportParameters(false);
        Console.WriteLine(Convert.ToBase64String([.. parameters.Q.X!, .. parameters.Q.Y!]));
        return 0;
    }

    private static int Sign(Dictionary<string, string> options)
    {
        string version = Required(options, "--version").Trim();
        string artifact = Required(options, "--artifact");
        string url = Required(options, "--url").Trim();
        string output = Required(options, "--out");
        string keyVariable = options.TryGetValue("--private-key-env", out string? name) ? name : "HWPSAVEHOOK_UPDATE_PRIVATE_KEY";
        int days = options.TryGetValue("--expires-in-days", out string? daysText) ? int.Parse(daysText) : 365;
        if (!Version.TryParse(version, out _)) throw new FormatException($"Invalid version: {version}");
        if (days <= 0) throw new FormatException("--expires-in-days must be positive.");

        using var archive = File.OpenRead(artifact);
        long size = archive.Length;
        UpdateManifestVerifier.ValidateArtifact(url, size);
        string? keyText = Environment.GetEnvironmentVariable(keyVariable);
        if (string.IsNullOrWhiteSpace(keyText)) throw new ArgumentException($"Environment variable {keyVariable} is not set.");
        using ECDsa key = ECDsa.Create();
        key.ImportPkcs8PrivateKey(Convert.FromBase64String(keyText.Trim()), out _);
        if (key.ExportParameters(false).Curve.Oid.Value != ECCurve.NamedCurves.nistP256.Oid.Value)
            throw new CryptographicException("The update signing key must use ECDSA P-256.");

        string sha256 = Convert.ToHexString(SHA256.HashData(archive)).ToLowerInvariant();
        string expires = DateTimeOffset.UtcNow.AddDays(days).ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture);
        byte[] payload = UpdateManifestVerifier.CanonicalPayload(version, url, sha256, size, expires);
        string signature = Convert.ToBase64String(key.SignData(payload, HashAlgorithmName.SHA256));

        var manifest = new JsonObject
        {
            ["version"] = version,
            ["artifact_url"] = url,
            ["sha256"] = sha256,
            ["size"] = size,
            ["expires_at"] = expires,
            ["signature"] = signature,
        };
        string json = manifest.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n";
        if (System.Text.Encoding.UTF8.GetByteCount(json) > UpdateManifestVerifier.MaxManifestBytes)
            throw new FormatException("The signed update manifest exceeds the client size limit.");
        File.WriteAllText(output, json);
        Console.WriteLine($"Signed {output} ({size} bytes, sha256 {sha256}).");
        return 0;
    }

    private static int VerifyRelease(Dictionary<string, string> options)
    {
        string manifest = Required(options, "--manifest");
        string archive = Required(options, "--artifact");
        Version version = Version.Parse(Required(options, "--version").Trim());
        UpdateInstaller.VerifyRelease(manifest, archive, version);
        Console.WriteLine($"Verified release manifest for {version}.");
        return 0;
    }

    private static string Required(Dictionary<string, string> options, string name) =>
        options.TryGetValue(name, out string? value) && !string.IsNullOrWhiteSpace(value)
            ? value : throw new ArgumentException($"Missing {name}.");
}
