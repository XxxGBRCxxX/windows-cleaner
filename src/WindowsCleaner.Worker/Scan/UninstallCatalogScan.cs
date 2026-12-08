using System.Diagnostics;
using Microsoft.Win32;
using WindowsCleaner.Core.Models;
using WindowsCleaner.Core.Rules;
using WindowsCleaner.Core.Util;

namespace WindowsCleaner.Worker.Scan;

/// <summary>
/// 已安装程序清单（卸载入口的唯一来源）。HKLM/HKCU × 32/64 四个位置都要读，
/// 否则 32 位程序与只装了当前用户的程序会整个漏掉。
/// </summary>
public sealed class UninstallCatalogScan : IScanProbe
{
    public string Name => "已安装程序";

    private const string UninstallKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";

    public Task<ProbeResult> RunAsync(ScanContext ctx, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var items = new List<TraceItem>();
        var problems = new List<string>();

        foreach (var hive in new[] { RegistryHive.LocalMachine, RegistryHive.CurrentUser })
        {
            foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                    using var root = baseKey.OpenSubKey(UninstallKey);
                    if (root is null) continue;

                    foreach (var subName in root.GetSubKeyNames())
                    {
                        using var entry = root.OpenSubKey(subName);
                        if (entry is null) continue;

                        var displayName = entry.GetValue("DisplayName") as string;
                        if (string.IsNullOrWhiteSpace(displayName)) continue;

                        var systemComponent = entry.GetValue("SystemComponent") as int? ?? 0;
                        var uninstallString = entry.GetValue("UninstallString") as string;
                        var quietUninstall = entry.GetValue("QuietUninstallString") as string;
                        var installLocation = entry.GetValue("InstallLocation") as string;
                        var publisher = entry.GetValue("Publisher") as string ?? "";
                        var version = entry.GetValue("DisplayVersion") as string ?? "";
                        var icon = entry.GetValue("DisplayIcon") as string ?? "";
                        var estimated = entry.GetValue("EstimatedSize") as int? ?? 0;

                        var hiveText = hive == RegistryHive.LocalMachine ? "HKLM" : "HKCU";
                        var viewText = view == RegistryView.Registry32 ? "（32 位视图）" : "";
                        var sourceKey = $@"{hiveText}\{UninstallKey}\{subName}{viewText}";

                        var exePath = CmdLine.Split(uninstallString).ExePath;
                        if (exePath is null && !string.IsNullOrWhiteSpace(icon))
                            exePath = CmdLine.Split(icon.Trim('"')).ExePath;

                        var item = ctx.Item(TraceCategory.UninstallEntry, displayName, sourceKey, exePath, uninstallString);
                        item.PersistenceChain.Add("已安装程序：" + displayName);
                        if (!string.IsNullOrEmpty(version)) item.PersistenceChain.Add("版本 " + version);
                        item.Evidence["注册表位置"] = $@"{hiveText}\{UninstallKey}\{subName}{viewText}";
                        if (!string.IsNullOrWhiteSpace(version)) item.Evidence["版本"] = version;
                        if (!string.IsNullOrWhiteSpace(publisher)) item.Evidence["发布者"] = publisher;
                        if (!string.IsNullOrWhiteSpace(installLocation)) item.Evidence["安装目录"] = installLocation;
                        item.Evidence["卸载命令"] = string.IsNullOrWhiteSpace(uninstallString) ? "（没有卸载程序）" : uninstallString;
                        if (!string.IsNullOrWhiteSpace(quietUninstall)) item.Evidence["静默卸载命令"] = quietUninstall;
                        if (estimated > 0) item.Evidence["占用"] = (estimated / 1024.0).ToString("0.0") + " MB";
                        if (systemComponent != 0) item.Evidence["系统组件"] = "是";

                        var installMissing = !string.IsNullOrWhiteSpace(installLocation) && !Directory.Exists(installLocation);
                        if (installMissing) item.Evidence["安装目录"] = installLocation + "（不存在）";

                        var input = new RiskInput
                        {
                            Path = exePath,
                            CommandLine = uninstallString,
                            Publisher = publisher,
                            DisplayName = displayName,
                            Signature = ctx.Deep ? ctx.Signature(exePath) : null,
                            TargetMissing = string.IsNullOrWhiteSpace(uninstallString) && string.IsNullOrWhiteSpace(quietUninstall),
                        };
                        item.Signature = input.Signature;

                        if (string.IsNullOrWhiteSpace(quietUninstall) && string.IsNullOrWhiteSpace(uninstallString))
                        {
                            input.ExtraScore += 15;
                            input.ExtraReasons.Add("这个程序没有注册卸载命令，只能用「服务/驱动熔断流程」清理");
                        }
                        if (systemComponent != 0)
                        {
                            input.ExtraScore += 10;
                            input.ExtraReasons.Add("标记为系统组件（通常不该被用户卸载）");
                        }

                        item.Detail = string.IsNullOrWhiteSpace(quietUninstall) && string.IsNullOrWhiteSpace(uninstallString)
                            ? "没有卸载程序：本工具会先检查它的服务和驱动，按「熔断」顺序清理，不会直接删目录。"
                            : "有卸载程序：优先调用它自己的卸载，再扫残留。";

                        item.Removal = new RemovalAction
                        {
                            Kind = RemovalKind.RunUninstaller,
                            Target = !string.IsNullOrWhiteSpace(quietUninstall) ? quietUninstall : uninstallString ?? "",
                            RequiresElevation = hive == RegistryHive.LocalMachine,
                            IsReversible = true,
                            Description = string.IsNullOrWhiteSpace(uninstallString) && string.IsNullOrWhiteSpace(quietUninstall)
                                ? "没有卸载程序，进入「无卸载程序」熔断流程"
                                : "调用程序自带的卸载程序",
                        };

                        items.Add(ctx.Finalize(item, input));
                    }
                }
                catch (UnauthorizedAccessException)
                {
                    problems.Add($"{hive}/{view} 没有读权限");
                }
                catch (Exception ex)
                {
                    problems.Add($"{hive}/{view} 读取失败：{ex.Message}");
                }
            }
        }

        sw.Stop();
        return Task.FromResult(problems.Count > 0
            ? ProbeResult.Partial(Name, items, string.Join("；", problems), sw.ElapsedMilliseconds)
            : ProbeResult.Ok(Name, items, sw.ElapsedMilliseconds));
    }
}
