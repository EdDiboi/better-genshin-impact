using System.IO;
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
        using var done = new ManualResetEventSlim();
        using var runner = AssemblyRunner.WithoutAppDomain(Path.GetFullPath("BetterGenshinImpact.UnitTest.dll"));
        string[] sections = ["AutoArtifactSalvageTests", "AutoDomainTests", "AutoFightTests", "AutoFishingTests",
            "AutoPathingTests", "GetGridIconsTests", "ResinPlanTests", "MusicTests"];
        runner.TestCaseFilter = test => sections.Any(section => test.TestMethod.TestClass.Class.Name.Contains("." + section + "."));
        int executed = 0, errors = 0;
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
        return done.Wait(TimeSpan.FromMinutes(15)) && executed > 0 && errors == 0 ? 0 : 1;
    }
}
