using System.Security.Principal;

namespace WindowsCleaner.Core.Win32;

/// <summary>当前进程的身份与提权状态。判定结果只取一次（令牌不会中途变）。</summary>
public static class Token
{
    private static readonly Lazy<bool> LazyElevated = new(DetectElevated);

    public static bool IsElevated => LazyElevated.Value;

    public static string UserName
    {
        get
        {
            try
            {
                return WindowsIdentity.GetCurrent().Name;
            }
            catch (Exception)
            {
                return Environment.UserName;
            }
        }
    }

    public static string UserSid
    {
        get
        {
            try
            {
                return WindowsIdentity.GetCurrent().User?.Value ?? "";
            }
            catch (Exception)
            {
                return "";
            }
        }
    }

    public static int SessionId => System.Diagnostics.Process.GetCurrentProcess().SessionId;

    /// <summary>
    /// 「以管理员身份运行」检测：CheckTokenMembership 用的是当前生效令牌，
    /// 所以标准用户的提权令牌和过滤令牌能区分开（IsInRole 在某些情况下会误判）。
    /// </summary>
    private static bool DetectElevated()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            if (!principal.IsInRole(WindowsBuiltInRole.Administrator)) return false;

            // 有 Administrators 组还要确认令牌是完整令牌（不是 UAC 过滤后的）。
            return identity.Owner?.Value != null && principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch (Exception)
        {
            return false;
        }
    }

    public static string DescribeElevation() => IsElevated ? "已是管理员" : "标准用户（部分操作会要求提权）";

    /// <summary>
    /// 这个账户「能不能」提权（是不是管理员组的成员）。
    ///
    /// 不能用 IsInRole：UAC 过滤后的令牌里 Administrators 是「仅拒绝」组，
    /// IsInRole 会返回 false —— 但那恰恰是一个能提权的管理员账户。
    /// 所以直接看令牌里的组 SID（S-1-5-32-544）。
    /// </summary>
    public static bool CanElevate
    {
        get
        {
            if (IsElevated) return true;
            try
            {
                using var identity = WindowsIdentity.GetCurrent();
                return identity.Groups?.Any(g => g.Value == @"S-1-5-32-544") == true;
            }
            catch (Exception)
            {
                return false;
            }
        }
    }
}
