using System.IO;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Recognition.ONNX;
using BetterGenshinImpact.Platform.Wine;
using BetterGenshinImpact.ViewModel.Pages.View;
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
        if (args is ["companion-ncnn"] or ["desktop-ncnn-config"])
        {
            CheckNcnnSettings(args[0] == "companion-ncnn");
            return 0;
        }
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

    /// <summary>验证迁移的 Vulkan 配置、选择 ncnn 以及恢复默认均不会在配套程序中访问 Vulkan。</summary>
    private static void CheckNcnnSettings(bool companion)
    {
        if (Fischless.GameCapture.MacOS.MacWindowCapture.IsAvailable != companion)
            throw new InvalidOperationException("Unexpected companion environment.");
        var expectedDefault = companion ? NcnnComputeMode.Cpu : NcnnComputeMode.Vulkan;
        if (new NcnnConfig().ComputeMode != expectedDefault)
            throw new InvalidOperationException("Unexpected default compute mode.");
        var imported = new HardwareAccelerationConfig { FormatVersion = 1, PreferredBackend = InferenceBackend.Ncnn };
        imported.Ncnn.UseOcr = true;
        imported.Ncnn.UseYolo = true;
        imported.Ncnn.ComputeMode = NcnnComputeMode.Vulkan;
        imported.Ncnn.GpuIndex = 2;
        InferenceRuntimeService.PrepareStartup(imported);
        if (imported.Ncnn.ComputeMode != NcnnComputeMode.Vulkan || imported.Ncnn.GpuIndex != 2)
            throw new InvalidOperationException("Imported Windows preference changed at startup.");
        if (NcnnBackendSettings.FromConfig(imported.Ncnn).EffectiveGpuIndex != (companion ? -1 : 2))
            throw new InvalidOperationException("Unexpected effective GPU index.");
        var settings = new NcnnSettingsViewModel(imported.Ncnn);
        try
        {
            if (!companion)
            {
                var choices = settings.NcnnComputeModeChoices.Select(choice => choice.Mode);
                if (!choices.SequenceEqual(new[]{ NcnnComputeMode.Vulkan, NcnnComputeMode.Cpu })
                    || !settings.IsNcnnVulkan || settings.HasDraftChanges)
                    throw new InvalidOperationException("Unexpected desktop defaults or choices.");
                Console.WriteLine("PASS desktop ncnn saved Vulkan selection, GPU index and available choices");
                return;
            }
            if (settings.HasDraftChanges)
                throw new InvalidOperationException("Opening an imported config created a pending change.");
            settings.NcnnComputeMode = NcnnComputeMode.Vulkan;
            if (settings.NcnnComputeModeChoices.Select(choice => choice.Mode).Single() != NcnnComputeMode.Cpu)
                throw new InvalidOperationException("Unsupported GPU mode is selectable.");
            settings.Activate();
            settings.ReloadAssets();
            if (!settings.IsNcnnCpu || settings.BuildDraft().EffectiveGpuIndex != -1 || settings.HasNcnnDevices)
                throw new InvalidOperationException("Opening the ncnn card must use CPU for the imported configuration.");
            settings.ResetToDefault();
            settings.Activate();
            if (!settings.IsNcnnCpu || settings.BuildDraft().EffectiveGpuIndex != -1 || settings.HasNcnnDevices)
                throw new InvalidOperationException("Restoring defaults must retain the companion CPU setting.");
        }
        finally
        {
            settings.Dispose();
        }
        Console.WriteLine("PASS companion ncnn settings, imported Vulkan route, CPU-only choices and reset");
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
