using System.Diagnostics;
using System.Reflection;
using Xunit;

namespace WindowsCleaner.Tests;

/// <summary>
/// 自带的最小测试运行器。
///
/// 为什么不用 `dotnet test`：vstest 的 testhost 在启动时会用
/// Process.EnableRaisingEvents 去监听父进程退出，本机环境里这一步被拒绝
/// （Win32Exception 5 拒绝访问），整个测试运行直接中止。
/// 这个运行器只做一件事：扫描 [Fact]/[Theory]+[InlineData] 并执行，
/// 断言仍然用 xunit 的 Assert（失败信息、比较语义都一样）。
///
/// 用法：dotnet run --project tests\WindowsCleaner.Tests -c Debug
/// </summary>
internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        var filter = args.FirstOrDefault(a => !a.StartsWith("-", StringComparison.Ordinal));
        var verbose = args.Contains("--verbose");

        var sw = Stopwatch.StartNew();
        var passed = 0;
        var failed = 0;
        var skipped = 0;
        var failures = new List<string>();

        var types = typeof(Program).Assembly.GetTypes()
            .Where(t => t.IsClass && !t.IsAbstract)
            .Where(t => filter is null || t.Name.Contains(filter, StringComparison.OrdinalIgnoreCase))
            .OrderBy(t => t.Name, StringComparer.Ordinal)
            .ToList();

        foreach (var type in types)
        {
            var methods = type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static)
                .Where(m => m.GetCustomAttributes<FactAttribute>(inherit: true).Any())
                .OrderBy(m => m.Name, StringComparer.Ordinal)
                .ToList();
            if (methods.Count == 0) continue;

            Console.WriteLine("■ " + type.Name);
            foreach (var method in methods)
            {
                var fact = method.GetCustomAttributes<FactAttribute>(inherit: true).First();
                if (!string.IsNullOrEmpty(fact.Skip))
                {
                    skipped++;
                    Console.WriteLine("  - 跳过 " + method.Name + "：" + fact.Skip);
                    continue;
                }

                var rows = GetInlineData(method);
                if (rows.Count == 0) rows.Add(Array.Empty<object?>());

                foreach (var row in rows)
                {
                    var label = method.Name + (row.Length > 0 ? "(" + string.Join(", ", row.Select(Format)) + ")" : "");
                    try
                    {
                        object? instance = method.IsStatic ? null : Activator.CreateInstance(type);
                        var result = method.Invoke(instance, NormalizeArgs(method, row));
                        if (result is Task task) await task.ConfigureAwait(false);
                        passed++;
                        if (verbose) Console.WriteLine("  ✓ " + label);
                    }
                    catch (Exception ex)
                    {
                        failed++;
                        var inner = ex is TargetInvocationException { InnerException: not null } tie ? tie.InnerException! : ex;
                        Console.WriteLine("  ✗ " + label);
                        Console.WriteLine("      " + inner.GetType().Name + "：" + Flatten(inner.Message));
                        if (inner.StackTrace is not null)
                        {
                            var frame = inner.StackTrace.Split('\n').FirstOrDefault(l => l.Contains("WindowsCleaner.Tests", StringComparison.Ordinal));
                            if (frame is not null) Console.WriteLine("      位置：" + frame.Trim());
                        }
                        failures.Add(label + "：" + Flatten(inner.Message));
                    }
                }
            }
        }

        sw.Stop();
        Console.WriteLine();
        Console.WriteLine($"结果：通过 {passed}，失败 {failed}，跳过 {skipped}，耗时 {sw.ElapsedMilliseconds} 毫秒");
        if (failed > 0)
        {
            Console.WriteLine();
            Console.WriteLine("失败清单：");
            foreach (var failure in failures) Console.WriteLine("  · " + failure);
            return 1;
        }
        Console.WriteLine("全部通过。");
        return 0;
    }

    private static object?[] NormalizeArgs(MethodInfo method, object?[] row)
    {
        var parameters = method.GetParameters();
        var result = new object?[parameters.Length];
        for (var i = 0; i < parameters.Length; i++)
        {
            var value = i < row.Length ? row[i] : null;
            var target = parameters[i].ParameterType;
            if (value is null)
            {
                result[i] = target.IsValueType ? Activator.CreateInstance(target) : null;
                continue;
            }
            result[i] = target.IsInstanceOfType(value) ? value : Convert.ChangeType(value, target);
        }
        return result;
    }

    private static string Format(object? value) => value switch
    {
        null => "null",
        string s => "\"" + s + "\"",
        bool b => b ? "true" : "false",
        _ => value.ToString() ?? "",
    };

    private static string Flatten(string text) => text.Replace("\r", " ").Replace("\n", " ");

    /// <summary>取 [InlineData] 的参数行；先试 Data 属性，再试 GetData(MethodInfo)。</summary>
    private static List<object?[]> GetInlineData(MethodInfo method)
    {
        var rows = new List<object?[]>();
        foreach (var attribute in method.GetCustomAttributes(inherit: true))
        {
            var attributeType = attribute.GetType();
            if (attributeType.Name != "InlineDataAttribute") continue;

            var dataProperty = attributeType.GetProperty("Data", BindingFlags.Public | BindingFlags.Instance);
            if (dataProperty?.GetValue(attribute) is object?[] values)
            {
                rows.Add(values);
                continue;
            }

            var getData = attributeType.GetMethod("GetData", new[] { typeof(MethodInfo) }) ??
                          attributeType.GetMethod("GetData", BindingFlags.Public | BindingFlags.Instance);
            if (getData is not null)
            {
                try
                {
                    if (getData.Invoke(attribute, new object[] { method }) is System.Collections.IEnumerable seq)
                    {
                        foreach (var item in seq)
                        {
                            if (item is object?[] array) rows.Add(array);
                        }
                    }
                }
                catch (Exception)
                {
                    // 取不到就把这条干掉，别影响其它用例。
                }
            }
        }
        return rows;
    }
}
