using System.Diagnostics;
using System.IO;
using System.Text;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Plugins.Hosting;
using BetterGenshinImpact.Core.Recognition.Ncnn;
using BetterGenshinImpact.Core.Recognition.OCR;
using BetterGenshinImpact.Core.Recognition.OCR.Engine;
using BetterGenshinImpact.Core.Recognition.OCR.Paddle;
using BetterGenshinImpact.Core.Recognition.ONNX;
using BetterGenshinImpact.Platform.Wine;
using Microsoft.Extensions.Logging.Abstractions;
using OpenCvSharp;
using SixLabors.ImageSharp.PixelFormats;
using Image = SixLabors.ImageSharp.Image;

internal static class Program
{
    /// <summary>显式选用 ncnn CPU，一项检查一个进程，不枚举 Vulkan 设备。</summary>
    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            Console.OutputEncoding = Encoding.UTF8;
            var config = new NcnnConfig { UseOcr = true, UseYolo = true };
            bool checkImport = Environment.GetEnvironmentVariable("CHECK_COMPANION_IMPORT") == "1";
            if (checkImport && config.ComputeMode != NcnnComputeMode.Cpu) throw new InvalidDataException("Fresh companion config did not choose CPU.");
            config.ComputeMode = checkImport ? NcnnComputeMode.Vulkan : NcnnComputeMode.Cpu;
            var settings = NcnnBackendSettings.FromConfig(config);
            if (settings.EffectiveGpuIndex != -1) throw new InvalidOperationException("ncnn CPU was not selected.");
            if (checkImport) Console.WriteLine("Fresh companion default was CPU; loading a saved Vulkan preference yielded effective GPU index -1 before inference.");
            WinePlatformAddon.ConfigureYaaglOpenCv();
            Console.WriteLine($"ncnn CPU index {settings.EffectiveGpuIndex}, threads det={settings.Det.Threads}, rec={settings.Rec.Threads}, yolo={settings.Yolo.Threads}.");
            var clock = Stopwatch.StartNew();
            switch (args.Single())
            {
                case "tensor": Tensor(settings, unaligned: false); break;
                case "unaligned": Tensor(settings, unaligned: true); break;
                case "detector": Detector(settings); break;
                case "recognizer": Recognizer(settings); break;
                case "ocr": Ocr(settings); break;
                case "tree": Tree(settings); break;
                case "archive": Archive(); break;
                default: throw new ArgumentException("Unknown check.");
            }
            Console.WriteLine($"PASS ncnn CPU {args[0]} in {clock.Elapsed.TotalSeconds:F2} s.");
            return 0;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine(e);
            return 1;
        }
    }

    /// <summary>通过随包 shim 加载带权重的卷积网络，逐个核对跨通道输出和动态形状。</summary>
    private static void Tensor(NcnnBackendSettings settings, bool unaligned)
    {
        var directory = Directory.CreateTempSubdirectory("yaagl-ncnn-");
        try
        {
            var param = Path.Combine(directory.FullName, "affine.param");
            var model = Path.Combine(directory.FullName, "affine.bin");
            File.WriteAllText(param, "7767517\n3 3\nInput input 0 1 x\nConvolution conv 1 1 x affine 0=2 1=1 5=1 6=4\nReLU positive 1 1 affine y\n", Encoding.ASCII);
            using (var file = new BinaryWriter(File.Create(model)))
            {
                file.Write(0); // ncnn ModelBin float32 权重标签，偏置按原生数组紧随其后。
                foreach (float number in new float[] { 2, -1, -1, 3, 1, -2 }) file.Write(number);
            }
            using var shim = new NcnnShim();
            using var session = new NcnnSession(shim, settings.Det.ToNetOptions(param, model, settings.EffectiveGpuIndex), 1, 0);
            if (unaligned)
                Check(3, 2, [-3, -1, 2, 4, 0, 5], [2, -4, 0, 3, 1, -1]);
            else
            {
                Check(4, 2, [-3, -1, 2, 4, 0, 5, 0.5f, -3], [2, -4, 0, 3, 1, -1, 2, 1.5f]);
                Check(2, 2, [0.5f, -3, 1, 3.25f], [2, 1.5f, -1, -2]);
            }
            void Check(int w, int h, float[] a, float[] b)
            {
                var expected = a.Zip(b, (x,y) => Math.Max(0, 2*x-y+1))
                    .Concat(a.Zip(b, (x,y) => Math.Max(0, -x+3*y-2))).ToArray();
                var result = session.Infer(NcnnInput.FromFloat("unused", [..a, ..b], w, h, 2));
                if (result.Info.Width != w || result.Info.Height != h || result.Info.Channels != 2
                    || !result.Data.SequenceEqual(expected))
                    throw new InvalidDataException($"Wrong {result.Info.ShapeText} output: [{string.Join(", ", result.Data)}]; expected [{string.Join(", ", expected)}].");
                Console.WriteLine($"Weighted convolution and ReLU {w}x{h}x2: [{string.Join(", ", result.Data)}].");
            }
        }
        finally { directory.Delete(true); }
    }

    /// <summary>使用官方动态检测模型和上游 96 像素样例，并检查边长变化。</summary>
    private static void Detector(NcnnBackendSettings settings)
    {
        using var detector = new NcnnDet(new NcnnShim(), NcnnModelPaths.OcrModelDirectory, OcrVersionConfig.PpOcrV6,
            settings.Det, settings.EffectiveGpuIndex);
        foreach (int size in new[] { 96, 128 })
        {
            using var input = new Mat(size, size, MatType.CV_8UC3, new Scalar(128, 64, 32));
            using var result = detector.RunRaw(input, out var content);
            if (content.Width != size || content.Height != size || result.Rows != size || result.Cols != size
                || !Cv2.CheckRange(result)) throw new InvalidDataException("Invalid dynamic ncnn detector output.");
            Console.WriteLine($"Official det_dyn: finite {result.Rows}x{result.Cols} map.");
        }
    }

    /// <summary>实际执行官方动态宽度识别网络并检查两种宽度的分数。</summary>
    private static void Recognizer(NcnnBackendSettings settings)
    {
        var labels = PaddleOcrService.PaddleOcrModelType.V6.RecLabel();
        if (labels.Count == 0) throw new InvalidDataException("Missing PP-OCRv6 characters.");
        using var rec = new NcnnRec(new NcnnShim(), NcnnModelPaths.OcrModelDirectory, labels, settings.Rec, settings.EffectiveGpuIndex);
        foreach (int width in new[] { 320, 128 })
        {
            using var line = new Mat(48, width, MatType.CV_8UC3, new Scalar(128, 64, 32));
            var result = rec.Run(line);
            if (!float.IsFinite(result.Score)) throw new InvalidDataException("Non-finite dynamic ncnn recognizer score.");
            Console.WriteLine($"Official rec_dyn: width {width}, score {result.Score:F6}.");
        }
    }

    /// <summary>检测和识别都使用官方 ncnn 模型，必须识别出随包截图中的已知文字。</summary>
    private static void Ocr(NcnnBackendSettings settings)
    {
        var type = PaddleOcrService.PaddleOcrModelType.V6;
        var backend = NcnnOcrBackend.Create(NullLogger.Instance, type, settings);
        using var service = new PaddleOcrService(backend, type);
        using var image = new Mat(PaddleOcrService.PaddleOcrModelType.TestImagePath);
        if (image.Empty()) throw new InvalidDataException("Missing packaged OCR sample.");
        var found = service.OcrResult(image);
        var (det, rec) = service.GetConfigName;
        var text = string.Join(" | ", found.Regions.Select(r => r.Text));
        Console.WriteLine($"Official {det} + {rec} on packaged image: {text}");
        if (!det.Contains("ncnn", StringComparison.OrdinalIgnoreCase) || !rec.Contains("ncnn", StringComparison.OrdinalIgnoreCase)
            || !text.Contains("每日委托")) throw new InvalidDataException("Expected daily commission prompt from ncnn.");
    }

    /// <summary>正式 ncnn YOLO 装配和解码必须在随包样例上给出至少一个有效检测框。</summary>
    private static void Tree(NcnnBackendSettings settings)
    {
        using var predictor = NcnnYoloBackend.Create(BgiOnnxModel.BgiTree, NullLogger.Instance, settings);
        if (predictor is not NcnnYoloPredictor) throw new InvalidDataException("Missing ncnn YOLO backend.");
        using var image = Image.Load<Rgb24>(InferenceTestImages.DomainTreePath);
        var boxes = predictor.Detect(image).ToArray();
        if (boxes.Length == 0 || boxes.Any(b => b.Confidence is <= 0 or > 1 || b.Bounds.Width <= 0 || b.Bounds.Height <= 0
            || b.Bounds.X < 0 || b.Bounds.Y < 0))
            throw new InvalidDataException("Official ncnn tree model returned no valid tree detection.");
        foreach (var box in boxes) Console.WriteLine($"Official bgi_tree: {box.Name.Name}, confidence {box.Confidence:F4}, bounds {box.Bounds}.");
    }

    /// <summary>使用发布版插件读取器检查官方源码构建的 ZIP，插件 DLL 无需执行。</summary>
    private static void Archive()
    {
        var zip = PluginPackageReader.Read(Path.GetFullPath("ncnn_models-1.0.0.zip"));
        if (zip.CompatibilityError != null || zip.Manifest.Id != "ncnn_models" || zip.Manifest.Entry != "BetterGI.Plugin.NcnnModels.dll"
            || zip.FileCount < 19 || zip.TotalBytes <= 40L*1024*1024)
            throw new InvalidDataException($"Incompatible plugin: {zip.CompatibilityError}, members={zip.FileCount}, bytes={zip.TotalBytes}.");
        Console.WriteLine($"Official plugin {zip.Manifest.Id}, {zip.FileCount} members, {zip.TotalBytes} bytes, host-compatible.");
    }
}
