using System.Diagnostics;
using System.Reflection;
using WindowsCleaner.Core.Models;
using WindowsCleaner.Core.Rules;

namespace WindowsCleaner.Worker.Scan;

/// <summary>
/// 启动文件夹（任务书 3.2.1）。用户级与公共级都要看：
/// 公共启动夹需要管理员才能删，所以动作要标 RequiresElevation。
/// .lnk 用 WScript.Shell 解析目标，解析不出来就如实写「无法解析目标」。
/// </summary>
public sealed class StartupFolderScan : IScanProbe
{
    public string Name => "启动文件夹";

    public Task<ProbeResult> RunAsync(ScanContext ctx, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var items = new List<TraceItem>();
        var problems = new List<string>();

        var folders = new (string Path, string Label, bool Common)[]
        {
            (Environment.GetFolderPath(Environment.SpecialFolder.Startup), "用户启动文件夹", false),
            (Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup), "公共启动文件夹", true),
        };

        foreach (var (folder, label, common) in folders)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) continue;

            try
            {
                foreach (var file in Directory.EnumerateFiles(folder))
                {
                    var name = Path.GetFileName(file);
                    if (name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)) continue;

                    var ext = Path.GetExtension(file).ToLowerInvariant();
                    string? targetPath = file;
                    string? targetArgs = null;
                    var resolution = "文件本身";

                    if (ext == ".lnk")
                    {
                        var resolved = ShortcutResolver.Resolve(file);
                        if (resolved is not null)
                        {
                            targetPath = resolved.TargetPath;
                            targetArgs = resolved.Arguments;
                            resolution = "快捷方式目标";
                        }
                        else
                        {
                            targetPath = null;
                            resolution = "快捷方式目标解析失败";
                        }
                    }
                    else if (ext is ".url")
                    {
                        var url = ShortcutResolver.ReadUrl(file);
                        targetPath = null;
                        targetArgs = url;
                        resolution = "网址快捷方式（.url）";
                    }

                    var sourceKey = Path.Combine(folder, name);
                    var item = ctx.Item(TraceCategory.StartupFolder, name, sourceKey, targetPath, targetArgs);
                    item.Signature = ext == ".lnk" || ext == ".exe" ? ctx.Signature(targetPath) : null;
                    item.PersistenceChain.Add(label + " → " + name);
                    if (targetPath is not null) item.PersistenceChain.Add("执行体：" + targetPath);
                    item.Evidence["文件"] = file;
                    item.Evidence["类型"] = resolution;
                    if (targetArgs is not null) item.Evidence["参数"] = targetArgs;
                    if (common) item.Evidence["作用域"] = "所有用户（需要管理员才能改）";

                    var missing = targetPath is null || !File.Exists(targetPath);
                    if (missing) item.Evidence["目标"] = "不存在或无法解析";

                    var input = new RiskInput
                    {
                        Path = targetPath,
                        CommandLine = targetArgs,
                        Signature = item.Signature,
                        TargetMissing = missing,
                    };

                    if (ext is ".bat" or ".cmd" or ".vbs" or ".js" or ".ps1")
                    {
                        input.ExtraScore += 25;
                        input.ExtraReasons.Add("启动文件夹里放脚本文件（而不是快捷方式）是很常见的自启手法");
                    }
                    if (ext is ".url")
                    {
                        input.ExtraScore += 20;
                        input.ExtraReasons.Add("启动文件夹里放的是网址快捷方式，开机就会打开某个网页");
                    }

                    item.Detail = "开机登录后会自动运行这个启动文件夹里的东西；删掉这条不会影响系统本身。";
                    items.Add(ctx.Finalize(item, input));
                }
            }
            catch (UnauthorizedAccessException)
            {
                problems.Add(label + " 没有读权限");
            }
            catch (Exception ex)
            {
                problems.Add(label + " 读取失败：" + ex.Message);
            }
        }

        sw.Stop();
        return Task.FromResult(problems.Count > 0
            ? ProbeResult.Partial(Name, items, string.Join("；", problems), sw.ElapsedMilliseconds)
            : ProbeResult.Ok(Name, items, sw.ElapsedMilliseconds));
    }
}

/// <summary>用 COM 的 WScript.Shell 解析快捷方式（不引第三方库，也不手写 .lnk 二进制格式）。</summary>
public static class ShortcutResolver
{
    private static Type? _shellType;
    private static bool _unavailable;

    public sealed record ShortcutInfo(string? TargetPath, string? Arguments, string? WorkingDirectory);

    public static ShortcutInfo? Resolve(string lnkPath)
    {
        var shell = CreateShell();
        if (shell is null) return null;

        object? shortcut = null;
        try
        {
            shortcut = _shellType!.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { lnkPath });
            if (shortcut is null) return null;

            var type = shortcut.GetType();
            var target = type.InvokeMember("TargetPath", BindingFlags.GetProperty, null, shortcut, null) as string;
            var args = type.InvokeMember("Arguments", BindingFlags.GetProperty, null, shortcut, null) as string;
            var workDir = type.InvokeMember("WorkingDirectory", BindingFlags.GetProperty, null, shortcut, null) as string;
            return new ShortcutInfo(string.IsNullOrWhiteSpace(target) ? null : target,
                string.IsNullOrWhiteSpace(args) ? null : args,
                string.IsNullOrWhiteSpace(workDir) ? null : workDir);
        }
        catch (Exception)
        {
            return null;
        }
        finally
        {
            if (shortcut is not null && System.Runtime.InteropServices.Marshal.IsComObject(shortcut))
                System.Runtime.InteropServices.Marshal.ReleaseComObject(shortcut);
            if (shell is not null && System.Runtime.InteropServices.Marshal.IsComObject(shell))
                System.Runtime.InteropServices.Marshal.ReleaseComObject(shell);
        }
    }

    /// <summary>.url 是纯文本 ini，直接读 URL= 一行。</summary>
    public static string? ReadUrl(string urlPath)
    {
        try
        {
            foreach (var line in File.ReadLines(urlPath))
            {
                if (line.StartsWith("URL=", StringComparison.OrdinalIgnoreCase)) return line[4..].Trim();
            }
        }
        catch (Exception)
        {
            // 读不到就返回 null。
        }
        return null;
    }

    private static object? CreateShell()
    {
        if (_unavailable) return null;
        try
        {
            _shellType ??= Type.GetTypeFromProgID("WScript.Shell");
            if (_shellType is null)
            {
                _unavailable = true;
                return null;
            }
            return Activator.CreateInstance(_shellType);
        }
        catch (Exception)
        {
            _unavailable = true;
            return null;
        }
    }
}
