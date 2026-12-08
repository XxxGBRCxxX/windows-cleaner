using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using WindowsCleaner.Core.Models;
using WindowsCleaner.Core.Win32;

namespace WindowsCleaner.Core.Signature;

/// <summary>
/// 数字签名校验。两条路都要走：
/// 1）文件内嵌签名（WinVerifyTrust + WINTRUST_FILE_INFO）；
/// 2）系统目录签名 catalog（CryptCATAdmin* + WINTRUST_CATALOG_INFO）。
/// 只查第一条会把 System32 下大量只有 catalog 签名的系统文件误报成「无签名」，
/// 那种误报会让整个风险判定的可信度塌掉。
/// </summary>
public static class SignatureChecker
{
    private sealed record CacheEntry(SignatureInfo Info, long Size, DateTime WriteUtc);

    private static readonly Dictionary<string, CacheEntry> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object CacheLock = new();

    /// <summary>带缓存的校验（同一路径且大小/修改时间未变则不重复调用 WinVerifyTrust）。</summary>
    public static SignatureInfo Check(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return new SignatureInfo { Status = SignatureStatus.Unknown, HResult = -1 };

        string full;
        try
        {
            full = Path.GetFullPath(path);
        }
        catch (Exception)
        {
            return new SignatureInfo { Status = SignatureStatus.Unknown, HResult = -2 };
        }

        FileInfo fi;
        try
        {
            fi = new FileInfo(full);
            if (!fi.Exists) return new SignatureInfo { Status = SignatureStatus.Unknown, HResult = -3 };
        }
        catch (Exception)
        {
            return new SignatureInfo { Status = SignatureStatus.Unknown, HResult = -4 };
        }

        lock (CacheLock)
        {
            if (Cache.TryGetValue(full, out var hit) && hit.Size == fi.Length && hit.WriteUtc == fi.LastWriteTimeUtc)
                return hit.Info.Clone();
        }

        var info = CheckUncached(full, fi);
        lock (CacheLock)
        {
            if (Cache.Count > 4000) Cache.Clear();
            Cache[full] = new CacheEntry(info, fi.Length, fi.LastWriteTimeUtc);
        }
        return info.Clone();
    }

    public static SignatureInfo CheckUncached(string fullPath, FileInfo fi)
    {
        var info = new SignatureInfo();

        // 文件版本信息：即便没有签名，公司名/产品名也是判据之一。
        try
        {
            var vi = FileVersionInfo.GetVersionInfo(fullPath);
            info.CompanyName = vi.CompanyName ?? "";
            info.ProductName = vi.ProductName ?? "";
            info.FileDescription = vi.FileDescription ?? "";
        }
        catch (Exception)
        {
            // 读不到版本信息不是错误。
        }

        var verify = VerifyEmbedded(fullPath);
        info.HResult = verify;

        if (verify == 0)
        {
            info.Status = SignatureStatus.ValidEmbedded;
            FillSignerFromFile(info, fullPath);
            return info;
        }

        // 「文件里没有签名」和「有签名但被吊销/不信任」是两件事：
        // 前者要去查 catalog，后者必须原样报 Invalid（可能是被替换过的系统文件）。
        if (verify is SignatureNative.TRUST_E_NOSIGNATURE
            or SignatureNative.TRUST_E_SUBJECT_FORM_UNKNOWN
            or SignatureNative.TRUST_E_PROVIDER_UNKNOWN)
        {
            var catalog = VerifyCatalog(fullPath);
            if (catalog.Result == 0)
            {
                info.Status = SignatureStatus.ValidCatalog;
                info.HResult = 0;
                if (!string.IsNullOrEmpty(catalog.CatalogFile))
                {
                    info.Issuer = catalog.CatalogFile;
                    FillSignerFromCatalog(info, catalog.CatalogFile);
                }
                return info;
            }

            info.Status = verify == SignatureNative.TRUST_E_NOSIGNATURE
                ? SignatureStatus.Unsigned
                : SignatureStatus.Invalid;
            return info;
        }

        info.Status = SignatureStatus.Invalid;
        return info;
    }

    private static int VerifyEmbedded(string fullPath)
    {
        var filePathPtr = Marshal.StringToHGlobalUni(fullPath);
        var fileInfo = new SignatureNative.WINTRUST_FILE_INFO
        {
            cbStruct = (uint)Marshal.SizeOf<SignatureNative.WINTRUST_FILE_INFO>(),
            pcwszFilePath = filePathPtr,
            hFile = IntPtr.Zero,
            pgKnownSubject = IntPtr.Zero,
        };

        var fileInfoPtr = Marshal.AllocHGlobal(Marshal.SizeOf<SignatureNative.WINTRUST_FILE_INFO>());
        try
        {
            Marshal.StructureToPtr(fileInfo, fileInfoPtr, false);

            var data = new SignatureNative.WINTRUST_DATA
            {
                cbStruct = (uint)Marshal.SizeOf<SignatureNative.WINTRUST_DATA>(),
                dwUIChoice = SignatureNative.WTD_UI_NONE,
                fdwRevocationChecks = SignatureNative.WTD_REVOKE_NONE,
                dwUnionChoice = SignatureNative.WTD_CHOICE_FILE,
                pUnion = fileInfoPtr,
                dwStateAction = SignatureNative.WTD_STATEACTION_VERIFY,
                // 不联网取吊销列表：一次离线扫描不能因为网络卡住。
                dwProvFlags = 0x00000010 | 0x00001000 | 0x00002000,
            };

            var result = SignatureNative.WinVerifyTrust(IntPtr.Zero, SignatureNative.WINTRUST_ACTION_GENERIC_VERIFY_V2, ref data);

            // 必须显式关闭状态，否则 WinVerifyTrust 会持有资源。
            data.dwStateAction = SignatureNative.WTD_STATEACTION_CLOSE;
            _ = SignatureNative.WinVerifyTrust(IntPtr.Zero, SignatureNative.WINTRUST_ACTION_GENERIC_VERIFY_V2, ref data);

            return result;
        }
        finally
        {
            Marshal.FreeHGlobal(fileInfoPtr);
            Marshal.FreeHGlobal(filePathPtr);
        }
    }

    private static (int Result, string CatalogFile) VerifyCatalog(string fullPath)
    {
        var detailed = VerifyCatalogDetailed(fullPath);
        return (detailed.Result, detailed.CatalogFile);
    }

    /// <summary>带逐步诊断的目录签名校验（--selftest sig 会打印 trace，排错用）。</summary>
    public static (int Result, string CatalogFile, List<string> Trace) VerifyCatalogDetailed(string fullPath)
    {
        var hCatAdmin = IntPtr.Zero;
        var hFile = IntPtr.Zero;
        var hCatInfo = IntPtr.Zero;
        var catalogPathPtr = IntPtr.Zero;
        var memberTagPtr = IntPtr.Zero;
        var memberPathPtr = IntPtr.Zero;
        var catalogInfoPtr = IntPtr.Zero;
        var trace = new List<string>();

        try
        {
            var ok2 = SignatureNative.CryptCATAdminAcquireContext2(ref hCatAdmin, IntPtr.Zero, "SHA256", IntPtr.Zero, 0);
            trace.Add("AcquireContext2=" + ok2 + " err=" + Marshal.GetLastWin32Error());
            if (!ok2)
            {
                hCatAdmin = IntPtr.Zero;
                var ok1 = SignatureNative.CryptCATAdminAcquireContext(ref hCatAdmin, IntPtr.Zero, 0);
                trace.Add("AcquireContext(fallback)=" + ok1 + " err=" + Marshal.GetLastWin32Error());
                if (!ok1) return (-1, "", trace);
            }

            hFile = SignatureNative.CreateFileW(
                fullPath,
                SignatureNative.GENERIC_READ,
                SignatureNative.FILE_SHARE_READ | SignatureNative.FILE_SHARE_WRITE | SignatureNative.FILE_SHARE_DELETE,
                IntPtr.Zero,
                SignatureNative.OPEN_EXISTING,
                SignatureNative.FILE_ATTRIBUTE_NORMAL,
                IntPtr.Zero);

            if (hFile == SignatureNative.INVALID_HANDLE_VALUE)
            {
                trace.Add("CreateFile failed err=" + Marshal.GetLastWin32Error());
                return (-2, "", trace);
            }

            uint hashSize = 0;
            _ = SignatureNative.CryptCATAdminCalcHashFromFileHandle2(hCatAdmin, hFile, ref hashSize, null, 0);
            trace.Add("hashSize(probe)=" + hashSize + " err=" + Marshal.GetLastWin32Error());
            if (hashSize == 0 || hashSize > 128) hashSize = 64;

            var hash = new byte[hashSize];
            var hashOk = SignatureNative.CryptCATAdminCalcHashFromFileHandle2(hCatAdmin, hFile, ref hashSize, hash, 0);
            trace.Add("CalcHash2=" + hashOk + " size=" + hashSize + " err=" + Marshal.GetLastWin32Error());
            if (!hashOk) return (-3, "", trace);

            hCatInfo = SignatureNative.CryptCATAdminEnumCatalogFromHash(hCatAdmin, hash, hashSize, 0, IntPtr.Zero);
            trace.Add("EnumCatalog=" + (hCatInfo != IntPtr.Zero) + " err=" + Marshal.GetLastWin32Error());
            if (hCatInfo == IntPtr.Zero) return (SignatureNative.TRUST_E_NOSIGNATURE, "", trace);

            var catInfo = new SignatureNative.CATALOG_INFO
            {
                cbStruct = (uint)Marshal.SizeOf<SignatureNative.CATALOG_INFO>(),
                wszCatalogFile = "",
            };
            var infoOk = SignatureNative.CryptCATCatalogInfoFromContext(hCatInfo, ref catInfo, 0);
            trace.Add("CatalogInfo=" + infoOk + " file=" + catInfo.wszCatalogFile + " err=" + Marshal.GetLastWin32Error());
            if (!infoOk) return (-4, "", trace);

            var catalogFile = catInfo.wszCatalogFile;
            if (string.IsNullOrEmpty(catalogFile)) return (-5, "", trace);

            var memberTag = Convert.ToHexString(hash, 0, (int)hashSize);
            catalogPathPtr = Marshal.StringToHGlobalUni(catalogFile);
            memberTagPtr = Marshal.StringToHGlobalUni(memberTag);
            memberPathPtr = Marshal.StringToHGlobalUni(fullPath);

            var catData = new SignatureNative.WINTRUST_CATALOG_INFO
            {
                cbStruct = (uint)Marshal.SizeOf<SignatureNative.WINTRUST_CATALOG_INFO>(),
                pcwszCatalogFilePath = catalogPathPtr,
                pcwszMemberTag = memberTagPtr,
                pcwszMemberFilePath = memberPathPtr,
                hMemberFile = hFile,
                pbCalculatedFileHash = IntPtr.Zero,
                cbCalculatedFileHash = 0,
                pcCatalogContext = hCatInfo,
                hCatAdmin = hCatAdmin,
            };

            catalogInfoPtr = Marshal.AllocHGlobal(Marshal.SizeOf<SignatureNative.WINTRUST_CATALOG_INFO>());
            Marshal.StructureToPtr(catData, catalogInfoPtr, false);

            var data = new SignatureNative.WINTRUST_DATA
            {
                cbStruct = (uint)Marshal.SizeOf<SignatureNative.WINTRUST_DATA>(),
                dwUIChoice = SignatureNative.WTD_UI_NONE,
                fdwRevocationChecks = SignatureNative.WTD_REVOKE_NONE,
                dwUnionChoice = SignatureNative.WTD_CHOICE_CATALOG,
                pUnion = catalogInfoPtr,
                dwStateAction = SignatureNative.WTD_STATEACTION_VERIFY,
                dwProvFlags = 0x00000010 | 0x00001000 | 0x00002000,
            };

            var result = SignatureNative.WinVerifyTrust(IntPtr.Zero, SignatureNative.WINTRUST_ACTION_GENERIC_VERIFY_V2, ref data);
            trace.Add("WinVerifyTrust(catalog)=0x" + result.ToString("X8"));
            data.dwStateAction = SignatureNative.WTD_STATEACTION_CLOSE;
            _ = SignatureNative.WinVerifyTrust(IntPtr.Zero, SignatureNative.WINTRUST_ACTION_GENERIC_VERIFY_V2, ref data);
            return (result, catalogFile, trace);
        }
        catch (Exception ex)
        {
            trace.Add("异常：" + ex.Message);
            return (-99, "", trace);
        }
        finally
        {
            if (catalogInfoPtr != IntPtr.Zero) Marshal.FreeHGlobal(catalogInfoPtr);
            if (catalogPathPtr != IntPtr.Zero) Marshal.FreeHGlobal(catalogPathPtr);
            if (memberTagPtr != IntPtr.Zero) Marshal.FreeHGlobal(memberTagPtr);
            if (memberPathPtr != IntPtr.Zero) Marshal.FreeHGlobal(memberPathPtr);
            if (hCatInfo != IntPtr.Zero) SignatureNative.CryptCATAdminReleaseCatalogContext(hCatAdmin, hCatInfo, 0);
            if (hFile != IntPtr.Zero && hFile != SignatureNative.INVALID_HANDLE_VALUE) SignatureNative.CloseHandle(hFile);
            if (hCatAdmin != IntPtr.Zero) SignatureNative.CryptCATAdminReleaseContext(hCatAdmin, 0);
        }
    }

    private static void FillSignerFromFile(SignatureInfo info, string fullPath)
    {
        try
        {
            var cert = X509Certificate.CreateFromSignedFile(fullPath);
            ApplyCert(info, cert);
        }
        catch (Exception)
        {
            info.Signer = "签名者未知";
        }
    }

    private static void FillSignerFromCatalog(SignatureInfo info, string catalogFile)
    {
        try
        {
            if (!File.Exists(catalogFile)) return;
            var cms = new SignedCms();
            cms.Decode(File.ReadAllBytes(catalogFile));
            if (cms.SignerInfos.Count == 0) return;
            var cert = cms.SignerInfos[0].Certificate;
            if (cert is null) return;
            ApplyCert(info, cert);
        }
        catch (Exception)
        {
            // 目录签名有效但读不出签名者：如实写「目录签名」，不猜是谁。
            if (string.IsNullOrEmpty(info.Signer)) info.Signer = "目录签名（签名者读取失败）";
        }
    }

    private static void ApplyCert(SignatureInfo info, X509Certificate cert)
    {
        info.Signer = cert.Subject;
        info.SignerCommonName = ExtractCn(cert.Subject);
        info.Issuer = cert.Issuer;
        info.Thumbprint = cert is X509Certificate2 cert2 ? cert2.Thumbprint ?? "" : cert.GetCertHashString();
    }

    /// <summary>从 X500 名字里取 CN=...（不引入第三方解析器）。</summary>
    public static string ExtractCn(string? subject)
    {
        if (string.IsNullOrWhiteSpace(subject)) return "";
        foreach (var part in subject.Split(',', StringSplitOptions.TrimEntries))
        {
            if (part.StartsWith("CN=", StringComparison.OrdinalIgnoreCase))
            {
                var cn = part[3..].Trim().Trim('"');
                if (cn.Length > 0) return cn;
            }
        }
        return subject.Length > 80 ? subject[..80] : subject;
    }
}
