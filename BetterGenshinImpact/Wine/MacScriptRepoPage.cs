using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Script.WebView;
using Fischless.GameCapture.MacOS;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BetterGenshinImpact.Platform.Wine;

/// <summary>
/// 在 macOS 原生窗口中打开与 Windows 版相同的脚本仓库页面。
/// Wine 中没有 WebView2：BetterGI 在回环地址提供页面和 repoWebBridge 调用，配套程序用系统 WebKit 显示页面。
/// </summary>
internal static class MacScriptRepoPage
{
    /// <summary>请求配套程序打开网页窗口的首个请求字（"WEBV"）。</summary>
    private const uint WebMagic = 0x56424557;

    /// <summary>页面调用桥接接口时携带的令牌，阻止其他网页跨站调用。</summary>
    private static readonly string Token = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));

    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static WebApplication? _server;
    private static int _port;

    /// <summary>
    /// 页面中的 chrome.webview.hostObjects.repoWebBridge：每次调用转为对本机服务的请求，与 WebView2 的异步代理一样返回 Promise。
    /// </summary>
    private static string BridgeScript => $$"""
        <script>
        (() => {
          const call = (name, args) => fetch('/bridge/' + encodeURIComponent(name), {
            method: 'POST',
            headers: { 'Content-Type': 'application/json', 'X-BetterGI-Bridge': '{{Token}}' },
            body: JSON.stringify(args)
          }).then(r => r.json()).then(r => { if (r.error) throw new Error(r.error); return r.value; });
          const bridge = new Proxy({}, { get: (_, name) => typeof name !== 'string' || name === 'then' ? undefined : (...args) => call(name, args) });
          window.chrome = window.chrome || {};
          window.chrome.webview = { hostObjects: { repoWebBridge: bridge }, addEventListener() {}, removeEventListener() {}, postMessage() {} };
        })();
        </script>
        """;

    /// <summary>启动本机页面服务并请求配套程序打开窗口；失败时返回 false，由调用方改用内置列表。</summary>
    public static async Task<bool> OpenAsync(AllConfig config)
    {
        if (!MacWindowCapture.IsAvailable) return false;
        try
        {
            await Gate.WaitAsync();
            try
            {
                if (_server == null)
                {
                    _server = await StartServerAsync(config);
                }
            }
            finally
            {
                Gate.Release();
            }

            return await Task.Run(() => RequestWindow(_port));
        }
        catch (Exception e)
        {
            TaskControlLogger()?.LogWarning("无法在 macOS 窗口中打开脚本仓库：{Message}", e.Message);
            return false;
        }
    }

    private static ILogger? TaskControlLogger() => BetterGenshinImpact.GameTask.Common.TaskControl.Logger;

    /// <summary>页面文件与桥接接口只监听回环地址，端口由系统分配。</summary>
    private static async Task<WebApplication> StartServerAsync(AllConfig config)
    {
        var root = Global.Absolute(@"Assets\Web\ScriptRepo");
        var index = Path.Combine(root, "index.html");
        if (!File.Exists(index)) throw new FileNotFoundException("脚本仓库页面缺失", index);

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(o => o.Listen(IPAddress.Loopback, 0));
        var app = builder.Build();
        var bridge = new RepoWebBridge(config);

        // 页面是单个打包好的文件。Wine 中异步读取大文件可能不返回，启动时同步读取一次并缓存。
        var html = File.ReadAllText(index);
        var head = html.IndexOf("<head>", StringComparison.OrdinalIgnoreCase);
        html = head >= 0 ? html.Insert(head + "<head>".Length, BridgeScript) : BridgeScript + html;
        var page = System.Text.Encoding.UTF8.GetBytes(html);

        app.MapGet("/", context => WriteAsync(context, page, "text/html; charset=utf-8"));
        app.MapGet("/index.html", () => Results.Redirect("/"));
        app.MapPost("/bridge/{name}", context => InvokeBridge(bridge, (string)context.Request.RouteValues["name"]!, context));

        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        _port = new Uri(address).Port;
        return app;
    }

    /// <summary>按名称调用 RepoWebBridge 的公开方法；与 WebView2 一样在界面线程执行，方法内会弹出 BetterGI 对话框。</summary>
    private static async Task InvokeBridge(RepoWebBridge bridge, string name, HttpContext context)
    {
        if (context.Request.Headers["X-BetterGI-Bridge"] != Token)
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        var method = typeof(RepoWebBridge).GetMethod(name, BindingFlags.Public | BindingFlags.Instance);
        if (method == null || method.DeclaringType != typeof(RepoWebBridge))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        object reply;
        try
        {
            using var body = await JsonDocument.ParseAsync(context.Request.Body);
            var parameters = method.GetParameters();
            var args = new object?[parameters.Length];
            for (var i = 0; i < parameters.Length; i++)
            {
                args[i] = i < body.RootElement.GetArrayLength()
                    ? body.RootElement[i].Deserialize(parameters[i].ParameterType)
                    : parameters[i].HasDefaultValue ? parameters[i].DefaultValue : null;
            }

            var dispatcher = Application.Current.Dispatcher;
            var pending = await dispatcher.InvokeAsync(() =>
            {
                // 订阅等操作会弹出 BetterGI 的确认框，先让 BetterGI 回到前台。
                if (name == nameof(RepoWebBridge.ImportUri) && Application.Current.MainWindow is { } main)
                {
                    MacAppActivation.RequestActivation(new WindowInteropHelper(main).Handle);
                }

                return method.Invoke(bridge, args);
            });
            object? value = pending;
            if (pending is Task task)
            {
                await task;
                value = method.ReturnType.IsGenericType ? task.GetType().GetProperty("Result")!.GetValue(task) : null;
            }

            reply = new { value };
        }
        catch (Exception e)
        {
            var inner = e is TargetInvocationException { InnerException: { } ie } ? ie : e;
            reply = new { error = inner.Message };
        }

        await WriteAsync(context, JsonSerializer.SerializeToUtf8Bytes(reply), "application/json; charset=utf-8");
    }

    /// <summary>Wine 中 Kestrel 一次发送数 MB 的响应会失败，分块写入并逐块刷新。</summary>
    private static async Task WriteAsync(HttpContext context, byte[] content, string contentType)
    {
        const int chunk = 64 * 1024;
        context.Response.ContentType = contentType;
        context.Response.ContentLength = content.Length;
        for (var offset = 0; offset < content.Length; offset += chunk)
        {
            await context.Response.Body.WriteAsync(content.AsMemory(offset, Math.Min(chunk, content.Length - offset)), context.RequestAborted);
            await context.Response.Body.FlushAsync(context.RequestAborted);
        }
    }

    /// <summary>请求配套程序打开（或切换到）页面窗口。</summary>
    private static bool RequestWindow(int port)
    {
        using var client = MacWindowCapture.Connect();
        var stream = client.GetStream();
        Span<byte> request = stackalloc byte[40];
        request.Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(request, WebMagic);
        BinaryPrimitives.WriteUInt32LittleEndian(request[4..], (uint)port);
        stream.Write(request);
        Span<byte> reply = stackalloc byte[4];
        stream.ReadExactly(reply);
        return BinaryPrimitives.ReadUInt32LittleEndian(reply) == 1;
    }
}
