using Avalonia;
using System;
using System.Threading;

namespace RVCInstaller;

// 独立进程检测：只允许一个安装器实例运行
static class SingleInstanceChecker
{
    private static Mutex? _mutex;
    private const string MutexName = "Global_RVCInstaller_SingleInstance_Mutex";
    public static bool EnsureSingleInstance()
    {
        bool createdNew;
        _mutex = new Mutex(true, MutexName, out createdNew);
        if (!createdNew)
        {
            _mutex = null;
        }
        return createdNew;
    }
}

sealed class Program
{
    // Initialization code. Don't use any Avalonia, third-party APIs or any
    // SynchronizationContext-reliant code before AppMain is called: things aren't initialized
    // yet and stuff might break.
    [STAThread]
    public static void Main(string[] args)
    {
        // 单实例检测
        if (!SingleInstanceChecker.EnsureSingleInstance())
        {
            // 使用原生Windows API弹窗，避免依赖WinForms
            ShowNativeMessageBox("RVC一键安装器已在运行，不能重复启动！", "提示");
            Environment.Exit(0);
        }
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    // 使用Win32 API弹窗，避免WinForms依赖
    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true, CharSet = System.Runtime.InteropServices.CharSet.Auto)]
    private static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);

    private static void ShowNativeMessageBox(string text, string caption)
    {
        // 0x30 = MB_ICONWARNING, 0x0 = MB_OK
        MessageBoxW(IntPtr.Zero, text, caption, 0x30);
    }

    // Avalonia configuration, don't remove; also used by visual designer.
    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
