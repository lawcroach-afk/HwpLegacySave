using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using HwpSaveHook.Launcher.Discovery;
using HwpSaveHook.Launcher.Inspection;

namespace HwpSaveHook.Launcher.Execution;

/// <summary>
/// HWP 저장 형식 유지를 위한 전용 런처.
/// 대상 Hwp.exe를 해시로 게이트한 뒤, 일치할 때만 CLR 프로파일러 환경변수를 설정해
/// 자식 프로세스로 띄운다. 불일치·프로파일러 없음이면 후킹 없이 그냥 실행(fail-safe).
/// 디스크·서명은 건드리지 않는다.
/// 설계: docs/superpowers/specs/2026-11-26-hwp-save-hook-design.md
/// </summary>

/// <summary>후킹 여부 결정.</summary>
public enum HookDecision
{
    /// <summary>대상 확인됨 + 프로파일러 존재 → 후킹하여 실행.</summary>
    Hook,
    /// <summary>해시 불일치·프로파일러 없음·사용자 강제 → 후킹 없이 그냥 실행(fail-safe).</summary>
    RunWithoutHook,
}

/// <summary>프로파일러를 로드할 CLR 종류. §7 미확정이면 Auto(양쪽 다 설정, 무해).</summary>
public enum ClrKind
{
    /// <summary>CLR 종류 미확정 → COR_*(.NET Framework)와 CORECLR_*(.NET Core) 모두 설정.</summary>
    Auto,
    /// <summary>.NET Framework 4.x → COR_* 패밀리만.</summary>
    NetFramework,
    /// <summary>.NET Core/5+ → CORECLR_* 패밀리만.</summary>
    NetCore,
}

/// <summary>해시 게이트 판정 결과.</summary>
public sealed record GateResult(HookDecision Decision, string Reason, string? ActualSha256);

/// <summary>
/// 프로파일러가 대상 메서드를 확인하는 방식.
/// Verified: 카탈로그의 MVID·토큰과 정확히 일치해야 한다.
/// Compatible: 이름·시그니처로 찾은 메서드가 런처가 분석한 토큰과 같으면 적용한다(검증되지 않은 빌드).
/// </summary>
public enum TargetMode
{
    Verified,
    Compatible,
}

/// <summary>실기 검증을 마친 한글 빌드.</summary>
public sealed record KnownHwpBuild(string Sha256, string Product, string FileVersion, Guid Mvid, int TargetToken);

/// <summary>
/// 검증된 빌드 목록. 새 빌드를 추가하면 profiler/Target.h의 VERIFIED_TARGETS에도 같은 MVID·토큰을 넣는다.
/// 값은 `hwp-save-hook inspect --hwp PATH`로 얻는다.
/// </summary>
public static class HwpBuildCatalog
{
    public static IReadOnlyList<KnownHwpBuild> Verified { get; } =
    [
        new("8211F34ED67E169C7A957A91BBACB6AA0DED64F642C3E5B112B1EA56CD6BCDD4",
            "한글 2022 교육기관용", "12.0.0.4645",
            new Guid("065aaa74-990a-4f2e-af36-4953def747ee"), 0x06000244),
    ];

    public static KnownHwpBuild? Find(string? sha256) => sha256 is null ? null
        : Verified.FirstOrDefault(build => string.Equals(build.Sha256, sha256, StringComparison.OrdinalIgnoreCase));
}

/// <summary>실행 계획(프로세스를 띄우기 전의 전체 결정). dry-run으로 그대로 출력 가능.</summary>
public sealed record LaunchPlan(
    string HwpPath,
    bool Hooked,
    string Reason,
    string? ProfilerPath,
    string Clsid,
    string? ActualSha256,
    string ExpectedSha256,
    IReadOnlyDictionary<string, string> ProfilerEnvironment)
{
    /// <summary>실행 파일 구조 분석 결과. 해시가 검증 목록에 있으면 분석을 생략한다.</summary>
    public HwpBuildInfo? Build { get; init; }

    /// <summary>후킹 시 프로파일러가 쓰는 확인 방식.</summary>
    public TargetMode TargetMode { get; init; } = TargetMode.Verified;

    /// <summary>ReJIT 대상 메서드 토큰. 실행 로그의 상태 판정에도 쓴다.</summary>
    public int TargetToken { get; init; } = SaveHookLauncher.DefaultTargetToken;

    /// <summary>사람이 읽는 빌드 이름(예: "한글 2022 교육기관용 12.0.0.4645").</summary>
    public string? BuildLabel { get; init; }
}

/// <summary>투명 실행(--open) 결과.</summary>
public sealed record TransparentLaunchResult(Process Process, bool AttachedProfiler);

public static class SaveHookLauncher
{
    /// <summary>지원 빌드. 한컴오피스 2022 한글 교육기관용 12.0.0.4645 x86.</summary>
    public const string DefaultExpectedSha256 =
        "8211f34ed67e169c7a957a91bbacb6aa0ded64f642c3e5b112b1ea56cd6bcdd4";

    /// <summary>지원 빌드의 대상 메서드 토큰(Hwp.HwpFrame::ConvertToHwpxPath).</summary>
    public const int DefaultTargetToken = 0x06000244;

    public const string TargetModeVariable = "HWP_SAVEHOOK_TARGET_MODE";
    public const string TargetTokenVariable = "HWP_SAVEHOOK_TARGET_TOKEN";

    /// <summary>프로파일러 COM 클래스 식별자. C++ 프로파일러의 CLSID와 반드시 일치해야 한다.</summary>
    public const string ProfilerClsid = "{E72ECB74-8EC7-43AE-B9F1-C03CAC1CACD3}";

    public static string DefaultProfilerPath =>
        Path.Combine(AppContext.BaseDirectory, "profiler", "HwpSaveHookProfiler.dll");

    /// <summary>파일의 SHA-256(대문자 16진). 존재하지 않으면 null.</summary>
    public static string? TryHashFile(string path)
    {
        try
        {
            using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            using SHA256 hash = SHA256.Create();
            return BitConverter.ToString(hash.ComputeHash(stream)).Replace("-", "");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    /// <summary>바이트의 SHA-256(대문자 16진). TryHashFile과 같은 형식이다.</summary>
    internal static string ToHexHash(byte[] bytes)
    {
        using SHA256 hash = SHA256.Create();
        return BitConverter.ToString(hash.ComputeHash(bytes)).Replace("-", "");
    }

    /// <summary>
    /// 프로파일러 attach용 환경변수. 레지스트리 등록을 피하려 *_PROFILER_PATH를 쓴다(설계 §4).
    /// 인라이닝 억제(COR_PRF_DISABLE_INLINING)와 ReJIT은 프로파일러가 SetEventMask로 처리하므로
    /// 여기서 설정하지 않는다. CLR 종류 미확정이면 Auto로 양쪽 패밀리를 모두 설정(무해).
    /// </summary>
    public static IReadOnlyDictionary<string, string> BuildProfilerEnvironment(
        string profilerDllPath, string clsid, ClrKind clrKind)
    {
        string fullPath = Path.GetFullPath(profilerDllPath);
        var env = new Dictionary<string, string>(StringComparer.Ordinal);

        if (clrKind is ClrKind.NetFramework or ClrKind.Auto)
        {
            env["COR_ENABLE_PROFILING"] = "1";
            env["COR_PROFILER"] = clsid;
            env["COR_PROFILER_PATH"] = fullPath;
            // 대상은 x86이므로 비트폭별 경로도 명시한다.
            env["COR_PROFILER_PATH_32"] = fullPath;
        }

        if (clrKind is ClrKind.NetCore or ClrKind.Auto)
        {
            env["CORECLR_ENABLE_PROFILING"] = "1";
            env["CORECLR_PROFILER"] = clsid;
            env["CORECLR_PROFILER_PATH"] = fullPath;
            env["CORECLR_PROFILER_PATH_32"] = fullPath;
        }

        return env;
    }

    /// <summary>해시·프로파일러 존재·환경변수를 묶어 실행 계획을 만든다. 프로세스는 띄우지 않는다.</summary>
    /// <param name="allowCompatible">
    /// 검증 목록에 없지만 대상 메서드 구조가 같은 빌드(한글 2018·2020·2024 등)에도 적용할지 여부.
    /// 사용자가 명시적으로 켰을 때만 true로 넘긴다.
    /// </param>
    public static LaunchPlan CreatePlan(
        string hwpPath, string profilerDllPath, string clsid, ClrKind clrKind, string expectedSha256,
        bool forceRunWithoutHook = false, bool allowCompatible = false)
    {
        string resolvedHwp = Path.GetFullPath(hwpPath);
        string resolvedProfiler = Path.GetFullPath(profilerDllPath);
        bool profilerExists = File.Exists(resolvedProfiler);
        // 해시와 구조 분석이 같은 바이트를 공유한다. 파일이 크거나 읽지 못하면
        // actual은 null이어서 hwp-unreadable로 거부된다(512MB 초과 포함).
        byte[]? image = HwpBuildInspector.TryReadImage(resolvedHwp);
        string? actual = image is null ? null : ToHexHash(image);
        KnownHwpBuild? known = HwpBuildCatalog.Find(actual);
        bool expectedMatch = actual is not null && string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase);

        // 검증된 빌드는 카탈로그 값을 쓰고, 그 밖에는 읽은 바이트로 구조를 직접 분석한다.
        // 버전은 카탈로그 빌드의 거부 경로(명시 핀 불일치) 진단에도 쓰이므로 actual이 있으면 읽는다.
        string? fileVersion = actual is not null ? HwpBuildInspector.TryGetFileVersion(resolvedHwp) : null;
        HwpBuildInfo? build = known is null && actual is not null ? HwpBuildInspector.InspectImage(image!, fileVersion) : null;
        string? label = known is not null ? $"{known.Product} {known.FileVersion}"
            : build is null ? null
            : string.Join(" ", new[] { build.ProductName, build.FileVersion }.Where(part => !string.IsNullOrEmpty(part)));

        GateResult gate;
        TargetMode mode = TargetMode.Verified;
        int token = known?.TargetToken ?? build?.TargetToken ?? DefaultTargetToken;
        if (forceRunWithoutHook)
        {
            gate = new GateResult(HookDecision.RunWithoutHook, "forced-no-hook", actual);
        }
        else if (!profilerExists)
        {
            gate = new GateResult(HookDecision.RunWithoutHook, "profiler-missing", actual);
        }
        else if (actual is null)
        {
            gate = new GateResult(HookDecision.RunWithoutHook, "hwp-unreadable", null);
        }
        else if (known is not null && (expectedMatch || IsDefaultExpected(expectedSha256)))
        {
            gate = new GateResult(HookDecision.Hook, "build-hash-match", actual);
        }
        else
        {
            // 검증 목록 밖의 빌드는 프로파일러도 이름·시그니처·토큰으로 다시 확인한다(compatible 모드).
            // --expected-sha256로 직접 지정한 해시가 맞으면 개발자 확인으로 보고 구조 판정 없이 시도한다.
            // image는 actual이 null이 아닐 때 non-null이다(위에서 함께 결정된다).
            build ??= HwpBuildInspector.InspectImage(image!, fileVersion);
            token = build.TargetToken ?? DefaultTargetToken;
            if (!expectedMatch && !IsDefaultExpected(expectedSha256))
            {
                // 사용자가 명시한 핀과 실제 해시가 다르면 구조가 맞아도 후킹하지 않는다.
                gate = new GateResult(HookDecision.RunWithoutHook, "expected-hash-mismatch", actual);
            }
            else
            {
                gate = expectedMatch && (known is not null || IsDefaultExpected(expectedSha256))
                    ? new GateResult(HookDecision.Hook, "build-hash-match", actual)
                    : expectedMatch
                        ? new GateResult(HookDecision.Hook, "explicit-hash-match", actual)
                        : EvaluateStructure(build, actual, allowCompatible);
            }
            mode = TargetMode.Compatible;
        }

        bool hooked = gate.Decision == HookDecision.Hook;
        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        if (hooked)
        {
            foreach (KeyValuePair<string, string> entry in BuildProfilerEnvironment(resolvedProfiler, clsid, clrKind))
            {
                env[entry.Key] = entry.Value;
            }
            env[TargetModeVariable] = mode == TargetMode.Compatible ? "compatible" : "verified";
            env[TargetTokenVariable] = $"0x{token:X8}";
        }

        return new LaunchPlan(
            resolvedHwp, hooked, gate.Reason,
            profilerExists ? resolvedProfiler : null,
            clsid, actual, expectedSha256, env)
        {
            Build = build,
            TargetMode = mode,
            TargetToken = token,
            BuildLabel = string.IsNullOrWhiteSpace(label) ? null : label,
        };
    }

    private static bool IsDefaultExpected(string expectedSha256) =>
        string.Equals(expectedSha256, DefaultExpectedSha256, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 검증 목록에 없는 빌드의 구조 판정. 네이티브 빌드나 대상 메서드가 없는 빌드는 후킹하지 않는다.
    /// 구조가 같아도 메서드의 의미가 바뀌었을 수 있으므로 사용자가 켠 경우에만 적용한다.
    /// </summary>
    public static GateResult EvaluateStructure(HwpBuildInfo? build, string? actual, bool allowCompatible)
    {
        if (build is null || build.Kind == HwpBuildKind.Unreadable)
        {
            return new(HookDecision.RunWithoutHook, "build-hash-mismatch", actual);
        }
        if (build.Kind == HwpBuildKind.Native)
        {
            return new(HookDecision.RunWithoutHook, "native-build-unsupported", actual);
        }
        if (!build.IsX86)
        {
            // x64 등 64비트 managed 빌드: 대상 메서드가 있어도 x86 프로파일러를 쓸 수 없다.
            // target-not-found로 뭉뚱그리면 사용자가 엉뚱한 방향(재설치 등)으로 대응한다.
            return new(HookDecision.RunWithoutHook, "unsupported-architecture", actual);
        }
        if (!build.HasTargetMethod)
        {
            return new(HookDecision.RunWithoutHook, "target-not-found", actual);
        }
        if (!build.TargetSemanticsMatch)
        {
            // 이름·시그니처는 같지만 본문이 에디션 판정·HWPX 경로 생성을 하지 않는다. false 반환의 의미를 보장할 수 없다.
            return new(HookDecision.RunWithoutHook, "target-semantics-differ", actual);
        }
        if (allowCompatible)
        {
            return new(HookDecision.Hook, "compatible-signature", actual);
        }
        return new(HookDecision.RunWithoutHook, "compatible-needs-opt-in", actual);
    }

    /// <summary>실행 계획의 빌드·적용 가능 여부를 사람이 읽는 문장으로 바꾼다. GUI와 투명 실행이 함께 쓴다.</summary>
    public static string DescribePlan(LaunchPlan? plan)
    {
        if (plan is null) return "한글 실행 파일을 찾지 못했습니다.";
        string label = plan.BuildLabel ?? "알 수 없는 한글 빌드";
        return plan.Reason switch
        {
            "build-hash-match" => $"{label} · 검증된 빌드 · HWP 저장 사용 가능",
            "explicit-hash-match" => $"{label} · 직접 지정한 해시와 일치 · HWP 저장 사용 가능(개발자 확인)",
            "expected-hash-mismatch" => "지정한 해시와 다른 한글 실행 파일입니다. --expected-sha256 값을 확인하세요.",
            "compatible-signature" => $"{label} · 검증되지 않은 빌드(실험) · 저장 형식 변환 코드 구조 일치",
            "compatible-needs-opt-in" => $"{label} · 검증되지 않은 빌드입니다. 구조가 같아 아래 '검증되지 않은 한글 버전에도 시도'를 켜면 적용할 수 있습니다.",
            "native-build-unsupported" => $"{label} · 이 버전의 Hwp.exe는 .NET 기반이 아니어서 이 방식으로 바꿀 수 없습니다. OFF로 일반 실행하세요.",
            "unsupported-architecture" => $"{label} · 64비트 빌드라서 32비트(x86) 프로파일러로 바꿀 수 없습니다. OFF로 일반 실행하세요.",
            "target-not-found" => $"{label} · 저장 형식 변환 코드를 찾지 못해 지원하지 않습니다. OFF로 일반 실행하세요.",
            "target-semantics-differ" => $"{label} · 저장 형식 변환 코드의 동작이 검증 빌드와 달라 적용하지 않습니다. OFF로 일반 실행하세요.",
            "profiler-missing" => "프로파일러 DLL이 없습니다. OFF로 바꾸면 일반 실행할 수 있습니다.",
            "build-hash-mismatch" => "다른 한글 빌드입니다. OFF로 바꾸면 일반 실행할 수 있습니다.",
            "hwp-unreadable" => "한글 실행 파일을 읽을 수 없습니다.",
            "forced-no-hook" => $"{label} · 일반 실행",
            _ => label,
        };
    }

    /// <summary>
    /// 계획대로 자식 Hwp.exe를 띄운다. 후킹 환경변수는 자식에게만 설정되고 상속된다.
    /// 이미 열려 있던 한글에는 영향 없다(설계 §6-4). 디스크·서명 무변경.
    /// </summary>
    public static Process Launch(LaunchPlan plan, IEnumerable<string>? hwpArguments = null, string? profilerLog = null)
    {
        ProcessStartInfo startInfo = CreateStartInfo(plan, applyProfiler: plan.Hooked, hwpArguments, profilerLog);
        return StartSingleInstance(IsHangulRunningInSession, () => Process.Start(startInfo)
            ?? throw new InvalidOperationException($"Failed to start {plan.HwpPath}."));
    }

    /// <summary>
    /// 투명 래퍼(--open)용 실행. 후킹 계획이면 한글 실행 여부와 관계없이 프로파일러를 연결한다.
    /// 한글이 이미 실행 중이면 새 프로세스는 문서를 기존 창으로 넘기고 바로 끝난다(약 0.3초 추가).
    /// 기존 창이 아직 준비되지 않아 새 프로세스가 독립 인스턴스로 남더라도 저장 모드를 적용한다.
    /// 시작이나 내보내기가 진행 중이면 같은 뮤텍스로 대기하고, 실행 직전에 설치 경로를 확인한다.
    /// </summary>
    public static TransparentLaunchResult LaunchTransparent(
        LaunchPlan plan, IEnumerable<string>? hwpArguments = null, string? profilerLog = null,
        RunningHangulState? approvedUnverifiedState = null) =>
        LaunchTransparentCore(plan, hwpArguments, profilerLog,
            startInfo => Process.Start(startInfo) ?? throw new InvalidOperationException($"Failed to start {plan.HwpPath}."),
            beforeStart: () =>
            {
                RunningHangulState current = HangulProcesses.GetStateForPath(plan.HwpPath,
                    plan.Hooked ? plan.TargetToken : null);
                // 잠금을 쥔 채 기다리면 동시에 연 다른 문서의 런처가 시간 초과된다. 시작 중이면 호출자가 잠금 밖에서 기다린다.
                bool starting = plan.Hooked && current is RunningHangulState.SomeUnhooked or RunningHangulState.Unknown &&
                                current != approvedUnverifiedState &&
                                HangulProcesses.HasStartingInstance(HangulProcesses.StartupWindow);
                ValidateTransparentState(plan.Hooked, current, approvedUnverifiedState, starting);
            });

    /// <param name="hangulStarting">
    /// 방금 시작된 한글이 있어 미적용·확인 불가가 시작 과정의 일시 상태일 수 있으면 true.
    /// 이때는 거부 대신 <see cref="HangulStartingException"/>으로 다시 시도를 요청한다.
    /// </param>
    internal static void ValidateTransparentState(bool hooked, RunningHangulState current,
        RunningHangulState? approvedUnverifiedState, bool hangulStarting = false)
    {
        if (current == RunningHangulState.OtherInstallation)
            throw new HangulAlreadyRunningException("다른 경로의 한글이 실행 중입니다. 문서를 저장하고 한글을 모두 닫은 뒤 다시 여세요.");
        if (hooked && current is RunningHangulState.SomeUnhooked or RunningHangulState.Unknown &&
            current != approvedUnverifiedState)
        {
            if (hangulStarting)
                throw new HangulStartingException("한글이 시작되는 중입니다. 잠시 후 다시 시도하세요.");
            throw new HangulAlreadyRunningException("한글의 HWP 저장 모드 상태가 바뀌었습니다. 파일을 다시 열어 현재 상태를 확인해 주세요.");
        }
    }

    internal static TransparentLaunchResult LaunchTransparentCore(
        LaunchPlan plan,
        IEnumerable<string>? hwpArguments,
        string? profilerLog,
        Func<ProcessStartInfo, Process> startProcess,
        string mutexName = @"Local\HwpSaveHook.Launch",
        Action? beforeStart = null,
        TimeSpan? mutexTimeout = null)
    {
        using var mutex = new Mutex(false, mutexName);
        bool ownsMutex;
        try { ownsMutex = mutex.WaitOne(mutexTimeout ?? TimeSpan.FromSeconds(5)); }
        catch (AbandonedMutexException) { ownsMutex = true; }
        if (!ownsMutex)
            throw new HangulAlreadyRunningException("한글 시작 또는 HWP 내보내기가 진행 중입니다. 작업이 끝난 뒤 문서를 다시 열어 주세요.");

        try
        {
            beforeStart?.Invoke();
            bool attachProfiler = plan.Hooked;
            ProcessStartInfo startInfo = CreateStartInfo(plan, attachProfiler, hwpArguments, profilerLog);
            return new TransparentLaunchResult(startProcess(startInfo), attachProfiler);
        }
        finally
        {
            mutex.ReleaseMutex();
        }
    }

    internal static ProcessStartInfo CreateStartInfo(
        LaunchPlan plan, bool applyProfiler, IEnumerable<string>? hwpArguments, string? profilerLog)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = plan.HwpPath,
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(plan.HwpPath) ?? Environment.CurrentDirectory,
        };

#if NETFRAMEWORK
        startInfo.Arguments = string.Join(" ", (hwpArguments ?? Enumerable.Empty<string>()).Select(QuoteArgument));
#else
        foreach (string argument in hwpArguments ?? Enumerable.Empty<string>())
        {
            startInfo.ArgumentList.Add(argument);
        }
#endif

        foreach (string family in new[] { "COR", "CORECLR" })
        {
            foreach (string suffix in new[] { "ENABLE_PROFILING", "PROFILER", "PROFILER_PATH", "PROFILER_PATH_32", "PROFILER_PATH_64" })
            {
                startInfo.Environment.Remove($"{family}_{suffix}");
            }
        }
        foreach (string name in new[] { TargetModeVariable, TargetTokenVariable, "HWP_SAVEHOOK_LOG" })
        {
            startInfo.Environment.Remove(name);
        }

        if (applyProfiler)
        {
            foreach (KeyValuePair<string, string> entry in plan.ProfilerEnvironment)
            {
                startInfo.Environment[entry.Key] = entry.Value;
            }

            if (profilerLog is not null)
            {
                startInfo.Environment["HWP_SAVEHOOK_LOG"] = Path.GetFullPath(profilerLog);
            }
        }

        return startInfo;
    }

    internal static T StartSingleInstance<T>(Func<bool> isRunning, Func<T> start, string mutexName = @"Local\HwpSaveHook.Launch")
    {
        using var mutex = new Mutex(false, mutexName);
        bool ownsMutex;
        try { ownsMutex = mutex.WaitOne(TimeSpan.FromSeconds(3)); }
        catch (AbandonedMutexException) { ownsMutex = true; }
        if (!ownsMutex) throw new HangulAlreadyRunningException("한글 시작, HWP 내보내기 또는 업데이트가 진행 중입니다. 작업이 끝난 뒤 다시 시도하세요.");

        try
        {
            if (isRunning()) throw new HangulAlreadyRunningException("실행 중인 한글이 있습니다. 열린 문서를 저장하고 한글을 모두 닫은 뒤 다시 시도하세요.");
            return start();
        }
        finally
        {
            mutex.ReleaseMutex();
        }
    }

    public static bool IsHangulRunningInSession()
    {
        using Process current = Process.GetCurrentProcess();
        int session = current.SessionId;
        Process[] instances = Process.GetProcessesByName("Hwp");
        try
        {
            foreach (Process instance in instances)
            {
                try
                {
                    if (instance.SessionId != session) continue;
                    if (instance.HasExited) continue;
                    // 같은 이름의 다른 프로그램 때문에 실행을 막지 않는다. 알 수 없으면 실행 중으로 본다.
                    if (!HangulProcesses.LooksLikeHangulInstance(instance)) continue;
                    return true;
                }
                catch (InvalidOperationException) when (instance.HasExited) { }
                catch (Win32Exception)
                {
                    // 같은 세션의 관리자 권한 Hwp.exe 등 핸들 조회가 거부되면 실행 중으로 간주한다.
                    return true;
                }
            }
            return false;
        }
        finally
        {
            foreach (Process instance in instances) instance.Dispose();
        }
    }

#if NETFRAMEWORK
    // Windows treats runs of backslashes specially before quotes and the closing delimiter.
    private static string QuoteArgument(string argument)
    {
        var quoted = new StringBuilder().Append('"');
        int backslashes = 0;
        foreach (char character in argument)
        {
            if (character == '\\')
            {
                backslashes++;
                continue;
            }
            quoted.Append('\\', character == '"' ? (backslashes * 2) + 1 : backslashes).Append(character);
            backslashes = 0;
        }
        return quoted.Append('\\', backslashes * 2).Append('"').ToString();
    }
#endif
}

public class HangulAlreadyRunningException(string message) : InvalidOperationException(message);

/// <summary>다른 런처가 방금 띄운 한글의 상태가 아직 정해지지 않았다. 잠금을 놓고 기다린 뒤 다시 시도한다.</summary>
public sealed class HangulStartingException(string message) : HangulAlreadyRunningException(message);
