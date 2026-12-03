using System.IO;
using BetterGenshinImpact.Platform.Wine;
using Xunit.Runners;

namespace YaaglReplay;

/// <summary>在 Wine 中直接运行 xUnit，避免 VSTest 的进程模块枚举依赖。</summary>
internal static class Program
{
    /// <summary>使用上游夹具、断言和跳过规则，错误或没有运行测试时返回非零。</summary>
    private static int Main()
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        Directory.SetCurrentDirectory(AppContext.BaseDirectory);
        WinePlatformAddon.ConfigureYaaglOpenCv();
        Console.WriteLine($"YAAGL OpenCV threads: {OpenCvSharp.Cv2.GetNumThreads()}");
        using var done = new ManualResetEventSlim();
        using var runner = AssemblyRunner.WithoutAppDomain(Path.GetFullPath("BetterGenshinImpact.UnitTest.dll"));
        runner.TestCaseFilter = test => test.TestMethod.TestClass.Class.Name.StartsWith("BetterGenshinImpact.UnitTest.GameTaskTests.", StringComparison.Ordinal)
            || test.TestMethod.TestClass.Class.Name.StartsWith("BetterGenshinImpact.UnitTest.ScriptTests.", StringComparison.Ordinal);
        int executed = 0, errors = 0;
        string lastStarted = "(discovery)";
        runner.OnTestStarting = test => Volatile.Write(ref lastStarted, test.TestDisplayName);
        runner.OnTestPassed = test => Console.WriteLine("PASS " + test.TestDisplayName);
        runner.OnTestFailed = test => Console.WriteLine($"FAIL {test.TestDisplayName}\n{test.ExceptionMessage}");
        runner.OnTestSkipped = test => Console.WriteLine("SKIP " + test.TestDisplayName);
        runner.OnErrorMessage = error =>
        {
            Interlocked.Increment(ref errors);
            Console.Error.WriteLine(error.ExceptionMessage);
        };
        runner.OnExecutionComplete = result =>
        {
            executed = result.TotalTests - result.TestsSkipped;
            Interlocked.Add(ref errors, result.TestsFailed);
            Console.WriteLine($"TOTAL {result.TotalTests} FAILED {result.TestsFailed} SKIPPED {result.TestsSkipped}");
            done.Set();
        };
        runner.Start(parallel: false);
        if (!done.Wait(TimeSpan.FromMinutes(15))
            || !SpinWait.SpinUntil(() => runner.Status == AssemblyRunnerStatus.Idle, TimeSpan.FromSeconds(5)))
        {
            Console.Error.WriteLine($"Replay timed out. Last started test: {Volatile.Read(ref lastStarted)}");
            // xUnit 不能释放仍在执行的运行器；终止独立的测试进程并保留失败状态。
            Environment.Exit(124);
        }
        return executed > 0 && errors == 0 ? 0 : 1;
    }
}
