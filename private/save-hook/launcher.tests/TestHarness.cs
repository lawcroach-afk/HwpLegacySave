using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;

namespace HwpSaveHook.Launcher.Tests;

/// <summary>자체 테스트가 공유하는 판정 집계·임시 폴더·자체 프로세스 실행.</summary>
internal sealed class TestHarness
{
    public int Total { get; private set; }
    public int Failures { get; private set; }

    public void Check(string name, bool condition)
    {
        Total++;
        if (condition)
        {
            Console.WriteLine($"  PASS  {name}");
        }
        else
        {
            Failures++;
            Console.WriteLine($"  FAIL  {name}");
        }
    }

    public string NewTempDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), "hwp-save-hook-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    public Process StartSelf(params string[] arguments)
    {
        string host = Environment.ProcessPath!;
        var start = new ProcessStartInfo(host) { UseShellExecute = false, CreateNoWindow = true };
        if (Path.GetFileNameWithoutExtension(host).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
        foreach (string argument in arguments) start.ArgumentList.Add(argument);
        return Process.Start(start)!;
    }

    public bool Try(Action action)
    {
        try { action(); return true; }
        catch (InvalidDataException) { return false; }
    }
}
