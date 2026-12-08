using System.Windows;
using WindowsCleaner.Core.Hosting;

namespace WindowsCleaner.UI;

/// <summary>
/// 整个产品的唯一入口。单文件发布后，三个角色共用一个 exe：
///
///   WindowsCleaner.exe                      → 界面（默认）
///   WindowsCleaner.exe --worker --pipe X    → 后台 Worker
///   WindowsCleaner.exe --elevator req.json  → 提权器 Elevator
///   WindowsCleaner.exe --selftest sig       → 后台诊断（便利入口）
///
/// 为什么角色分派要发生在 WPF 初始化之前：Worker/Elevator 不需要消息循环，
/// 先启动一个 WPF Application 再跑后台逻辑，既浪费又会把异常弹成窗口。
/// </summary>
internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        var selection = RoleSelector.Parse(args);

        switch (selection.Role)
        {
            case AppRole.Worker:
                ConsoleBridge.TryAttachToParent();
                return Worker.Program.RunAsync(selection.Remaining).GetAwaiter().GetResult();

            case AppRole.Elevator:
                ConsoleBridge.TryAttachToParent();
                return Elevator.Program.RunAsync(selection.Remaining).GetAwaiter().GetResult();

            default:
            {
                var app = new App();
                app.InitializeComponent();
                return app.Run();
            }
        }
    }
}
