using System.IO;
using BetterGenshinImpact.Platform.Wine;
using Xunit.Runners;

namespace YaaglReplay;

/// <summary>在 Wine 中直接运行 xUnit，避免 VSTest 的进程模块枚举依赖。</summary>
internal static class Program
{
    /// <summary>使用上游夹具、断言和跳过规则，错误或没有运行测试时返回非零。</summary>
    private static int Main(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        Directory.SetCurrentDirectory(AppContext.BaseDirectory);
        WinePlatformAddon.ConfigureYaaglOpenCv();
        Console.WriteLine($"YAAGL OpenCV threads: {OpenCvSharp.Cv2.GetNumThreads()}");
        using var done = new ManualResetEventSlim();
        using var runner = AssemblyRunner.WithoutAppDomain(Path.GetFullPath("BetterGenshinImpact.UnitTest.dll"));
        string suite = args.Single();
        runner.TestCaseFilter = test => Group(test.TestMethod.TestClass.Class.Name, test.TestMethod.Method.Name) == suite;
        Console.WriteLine($"Running {suite} in {AppContext.BaseDirectory}");
        if (suite == "native-layout")
        {
            Console.WriteLine($"Published ncnn shim: root={File.Exists("ncnn_shim.dll")} standard-development-layout={File.Exists(@"runtimes\win-x64\native\ncnn_shim.dll")} runtime-loader={BetterGenshinImpact.Core.Recognition.Ncnn.NcnnShim.IsSupported()}");
        }
        int executed = 0, errors = 0;
        string lastStarted = "(discovery)";
        runner.OnTestStarting = test =>
        {
            Volatile.Write(ref lastStarted, test.TestDisplayName);
            Console.WriteLine("START " + test.TestDisplayName);
        };
        runner.OnTestPassed = test => Console.WriteLine("PASS " + test.TestDisplayName);
        runner.OnTestFailed = test => Console.WriteLine($"FAIL {test.TestDisplayName}\n{test.ExceptionMessage}\n{test.ExceptionStackTrace}");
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
        if (!done.Wait(TimeSpan.FromMinutes(6))
            || !SpinWait.SpinUntil(() => runner.Status == AssemblyRunnerStatus.Idle, TimeSpan.FromSeconds(5)))
        {
            Console.Error.WriteLine($"Replay timed out. Last started test: {Volatile.Read(ref lastStarted)}");
            // xUnit 不能释放仍在执行的运行器；终止独立的测试进程并保留失败状态。
            Environment.Exit(124);
        }
        return executed > 0 && errors == 0 ? 0 : 1;
    }

    /// <summary>按依赖分组；缺少可选模型时不把上游提前返回的用例统计为已测试。</summary>
    private static string Group(string type, string method)
    {
        if (!type.StartsWith("BetterGenshinImpact.UnitTest.", StringComparison.Ordinal)) return "unselected";
        string name = type.Split('.').Last();
        switch (name)
        {
            case "HardwareAccelerationViewModelTests" when method is "SwitchBackend_UpdatesSubVmPurposeDefaults" or "UseCpuAsync_ResetsBackendDrafts":
                return "ncnn-switch";
            case "InventoryViewRefreshTests": return "inventory-ui";
            case "PuloniaRepositoryResourceTests": return "local-git";
            case "PaddleOcrServiceTests": return "generated-ocr";
            case "ChildSessionEnvironmentCheckTests": return "windows-diagnostics";
            case "PaddleOcrBackendIntegrationTests": return "optional-ncnn-models";
            case "NcnnBackendInferenceTests":
                return method switch
                {
                    "BackendRouter_RegisteredModels_ContainsSevenBuiltinModels" => "core",
                    "Shim_IsSupported_InStandardNativeLayout" => "native-layout",
                    _ => "optional-ncnn-models"
                };
            case "NcnnModelPluginTests" when method == "NcnnModelZip_IsRecognizedAsCompatiblePlugin":
                return "optional-ncnn-models";
        }

        if (type.Contains(".Pulonia.")) return "scheduler";
        if (type.Contains(".ServiceTests.")) return "services";
        if (type.Contains(".CoreTests.") || type.Contains(".GenshinTests.") || type.Contains(".HelperTests.")) return "core";
        return "unselected";
    }
}
