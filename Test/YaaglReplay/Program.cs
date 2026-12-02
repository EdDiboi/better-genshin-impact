using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using OpenCvSharp;
using Xunit.Runners;

namespace YaaglReplay;

/// <summary>在 Wine 中运行原有 xUnit 夹具并记录每个重放用例的进度和内存占用。</summary>
internal static class Program
{
    /// <summary>保存 Windows 报告的当前进程工作集和私有提交内存，以字节计。</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessMemoryCounters
    {
        public uint Size, PageFaultCount;
        public nuint PeakWorkingSetSize, WorkingSetSize, QuotaPeakPagedPoolUsage, QuotaPagedPoolUsage;
        public nuint QuotaPeakNonPagedPoolUsage, QuotaNonPagedPoolUsage, PagefileUsage, PeakPagefileUsage, PrivateUsage;
    }

    /// <summary>从当前进程的伪句柄读取计数，避免枚举 Wine 中的进程和模块。</summary>
    [DllImport("psapi.dll")]
    private static extern bool GetProcessMemoryInfo(nint process, ref ProcessMemoryCounters counters, uint size);

    /// <summary>保留默认 OpenCV 线程设置或显式使用单线程，并在同一进程中重复选中的测试。</summary>
    private static int Main()
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        Directory.SetCurrentDirectory(AppContext.BaseDirectory);
        string cases = Environment.GetEnvironmentVariable("YAAGL_REPLAY_CASES") ?? "full";
        string threads = Environment.GetEnvironmentVariable("YAAGL_REPLAY_OPENCV_THREADS") ?? "default";
        if (cases is not ("full" or "focused" or "bait" or "grid") || threads is not ("default" or "1"))
        {
            Console.Error.WriteLine("Invalid YAAGL_REPLAY_CASES or YAAGL_REPLAY_OPENCV_THREADS.");
            return 2;
        }

        if (!TryReadNumber("YAAGL_REPLAY_REPEATS", cases == "full" ? 1 : 8, 8, out int repeats)
            || !TryReadNumber("YAAGL_REPLAY_TIMEOUT_SECONDS", 900, 3600, out int timeoutSeconds))
            return 2;

        if (threads == "1")
            Cv2.SetNumThreads(1);
        Console.WriteLine($"CONFIG cases={cases} opencv_requested={threads} opencv_reported={Cv2.GetNumThreads()} repeats={repeats} timeout_seconds={timeoutSeconds}");
        bool passed = true;
        for (int pass = 1; pass <= repeats; pass++)
            passed &= RunPass(cases, pass, TimeSpan.FromSeconds(timeoutSeconds));
        return passed ? 0 : 1;
    }

    /// <summary>读取有界的正整数诊断配置。</summary>
    private static bool TryReadNumber(string name, int fallback, int maximum, out int value)
    {
        string raw = Environment.GetEnvironmentVariable(name);
        value = fallback;
        if (raw == null || int.TryParse(raw, out value) && value >= 1 && value <= maximum)
            return true;
        Console.Error.WriteLine($"Invalid {name}. Expected 1 through {maximum}.");
        return false;
    }

    /// <summary>完整运行沿用原筛选器，定向运行包含相关测试方法的全部上游数据行。</summary>
    private static bool IncludeCase(string cases, string type, string method)
    {
        const string tasks = "BetterGenshinImpact.UnitTest.GameTaskTests.";
        if (cases == "full")
            return type.StartsWith(tasks, StringComparison.Ordinal)
                || type.StartsWith("BetterGenshinImpact.UnitTest.ScriptTests.", StringComparison.Ordinal);

        bool bait = type == tasks + "AutoFishingTests.BehavioursTests"
            && method is "FindBaitTest_RecognitionShouldFail" or "ChooseBaitTest_VariousBait_ShouldSuccess"
                or "ChooseBaitTest_VariousBait_ShouldFail" or "ChooseBaitTest_AllBaitIgnored_Case1_FailureListShouldBeExpected"
                or "ChooseBaitTest_AllBaitIgnored_Case2_FailureListShouldBeExpected";
        bool grid = type == tasks + "Model.GameUI.GridScreenTests" && method == "GetGridIcons_ShouldBeRight";
        return cases == "bait" ? bait : cases == "grid" ? grid : bait || grid;
    }

    /// <summary>每轮使用独立的 xUnit 运行器；仅在执行完全结束后释放它并开始下一轮。</summary>
    private static bool RunPass(string cases, int pass, TimeSpan timeout)
    {
        var elapsed = Stopwatch.StartNew();
        using var done = new ManualResetEventSlim();
        using var runner = AssemblyRunner.WithoutAppDomain(Path.GetFullPath("BetterGenshinImpact.UnitTest.dll"));
        runner.TestCaseFilter = test => IncludeCase(cases, test.TestMethod.TestClass.Class.Name, test.TestMethod.Method.Name);
        int total = 0, skipped = 0, errors = 0;
        string lastStarted = "(discovery)";
        runner.OnTestStarting = test =>
        {
            Volatile.Write(ref lastStarted, test.TestDisplayName);
            var counters = new ProcessMemoryCounters { Size = (uint)Marshal.SizeOf<ProcessMemoryCounters>() };
            string memory = GetProcessMemoryInfo(-1, ref counters, counters.Size)
                ? $"ws_bytes={counters.WorkingSetSize} private_bytes={counters.PrivateUsage}"
                : "ws_bytes=unknown private_bytes=unknown";
            Console.WriteLine($"START pass={pass} elapsed_ms={elapsed.ElapsedMilliseconds} {memory} {test.TestDisplayName}");
        };
        runner.OnTestPassed = test => Console.WriteLine($"PASS {test.TestDisplayName} duration_s={test.ExecutionTime}");
        runner.OnTestFailed = test => Console.WriteLine($"FAIL {test.TestDisplayName} duration_s={test.ExecutionTime}\n{test.ExceptionMessage}");
        runner.OnTestSkipped = test => Console.WriteLine("SKIP " + test.TestDisplayName);
        runner.OnErrorMessage = error =>
        {
            Interlocked.Increment(ref errors);
            Console.Error.WriteLine(error.ExceptionMessage);
        };
        runner.OnExecutionComplete = result =>
        {
            total = result.TotalTests;
            skipped = result.TestsSkipped;
            Interlocked.Add(ref errors, result.TestsFailed);
            Console.WriteLine($"TOTAL {total} FAILED {result.TestsFailed} SKIPPED {skipped}");
            done.Set();
        };
        runner.Start(parallel: false);
        if (!done.Wait(timeout) || !SpinWait.SpinUntil(() => runner.Status == AssemblyRunnerStatus.Idle, TimeSpan.FromSeconds(5)))
        {
            Console.Error.WriteLine($"TIMEOUT pass={pass} elapsed_ms={elapsed.ElapsedMilliseconds} last_started={Volatile.Read(ref lastStarted)}");
            Console.Error.Flush();
            // 正在原生代码中阻塞的工作线程不能安全释放；在此结束本诊断进程，保留外部采样结果。
            Environment.Exit(124);
        }
        int expected = cases switch { "bait" => 10, "grid" => 4, "focused" => 14, _ => total };
        Console.WriteLine($"PASS SUMMARY pass={pass} executed={total - skipped} expected_total={expected} errors={errors} elapsed_ms={elapsed.ElapsedMilliseconds}");
        return total == expected && total > skipped && errors == 0;
    }
}
