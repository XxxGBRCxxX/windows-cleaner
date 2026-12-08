using System.Reflection;

namespace WindowsCleaner.Core.Util;

/// <summary>
/// 版本号的唯一来源：直接读程序集（Directory.Build.props 里的 &lt;Version&gt;）。
/// 背景：WorkerServer / SettingsView / Elevator 三处过去各自硬编码 "0.9.0"，
/// 项目升到 0.9.4 之后它们还在报 0.9.0 —— 用户反馈问题时给出的版本号是错的。
/// </summary>
public static class AppVersion
{
    public static string Current { get; } = Resolve();

    private static string Resolve()
    {
        try
        {
            var assembly = Assembly.GetEntryAssembly() ?? typeof(AppVersion).Assembly;

            var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (!string.IsNullOrWhiteSpace(informational))
                return informational.Split('+')[0];   // 去掉 SourceLink 附带的 commit 后缀

            var version = assembly.GetName().Version;
            return version == null ? "0.0.0" : $"{version.Major}.{version.Minor}.{Math.Max(0, version.Build)}";
        }
        catch (Exception)
        {
            return "0.0.0";
        }
    }
}
