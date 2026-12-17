using System;
using System.Windows;
using System.Windows.Media;
using BetterGenshinImpact.Helpers.Ui;
using Microsoft.Web.WebView2.Wpf;
using Wpf.Ui.Controls;

namespace BetterGenshinImpact.View.Controls.Webview;

public class WebpageWindow : Window
{
    public WebpagePanel? Panel => Content as WebpagePanel;

    public WebView2 WebView => Panel!.WebView;

    public WebpageWindow()
    {
        WebpagePanel wp = new();

        Content = wp;
        // Background = new SolidColorBrush(Color.FromRgb(0x20, 0x20, 0x20));
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        WindowHelper.TryApplySystemBackdrop(this);
    }

    /// <summary>
    /// 关闭窗口时释放网页，及时结束网页进程和媒体播放
    /// </summary>
    protected override void OnClosed(EventArgs e)
    {
        Panel?.Dispose();
        base.OnClosed(e);
    }

    public void NavigateToUri(Uri uri)
    {
        Panel?.NavigateToUri(uri);
        CloseIfOpenedInBrowser();
    }

    public void NavigateToHtml(string html)
    {
        Panel?.NavigateToHtml(html);
        CloseIfOpenedInBrowser();
    }

    public void NavigateToFile(string path)
    {
        Panel?.NavigateToFile(path);
        CloseIfOpenedInBrowser();
    }

    /// <summary>
    /// 是否已安排在窗口加载后关闭
    /// </summary>
    private bool _closeOnLoaded;

    /// <summary>
    /// macOS 上页面已交给系统默认浏览器打开时，窗口内没有内容，显示后立即关闭，避免留下空窗口
    /// </summary>
    private void CloseIfOpenedInBrowser()
    {
        if (Panel is not { IsOpenedInBrowser: true })
        {
            return;
        }

        if (IsLoaded)
        {
            Dispatcher.InvokeAsync(Close);
        }
        else if (!_closeOnLoaded)
        {
            _closeOnLoaded = true;
            Loaded += (_, _) => Dispatcher.InvokeAsync(Close);
        }
    }
}
