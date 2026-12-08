using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Win32.SafeHandles;

namespace Lumin4ti.Core.Services;

/// <summary>実行ファイルの Authenticode 署名と署名者を Windows の信頼ポリシーで検証する。</summary>
[SupportedOSPlatform("windows")]
public static class ExecutableTrustVerifier
{
    private static readonly Guid WinTrustActionGenericVerifyV2 =
        new("00AAC56B-CD44-11D0-8CC2-00C04FC295EE");

    private const int TrustENoSignature = unchecked((int)0x800B0100);

    /// <summary>
    /// Microsoft Store 配下の winget など、OS 提供物を Authenticode と Common Name で検証する。
    /// </summary>
    public static bool TryVerify(
        string? filePath,
        string expectedCommonName,
        out string failureReason)
        => TryVerify(filePath, expectedCommonName, AuthenticodeRevocationMode.CacheOnly, out failureReason);

    /// <summary>
    /// 指定した失効確認方式で、Authenticode署名と署名者Common Nameを検証する。
    /// ネットワークから取得したインストーラーでは <see cref="AuthenticodeRevocationMode.Online"/> を使う。
    /// </summary>
    public static bool TryVerify(
        string? filePath,
        string expectedCommonName,
        AuthenticodeRevocationMode revocationMode,
        out string failureReason)
        => TryVerifyCore(
            filePath,
            revocationMode,
            certificate => HasExpectedCommonName(certificate.Subject, expectedCommonName),
            out failureReason);

    /// <summary>
    /// OS 同梱バイナリ向け。埋め込み署名が無い (TRUST_E_NOSIGNATURE) 場合に限り、OS のカタログ署名を検証する。
    /// dwm.exe のようにカタログ署名だけのファイルに使い、取得物やアプリの検証には使わない。
    /// </summary>
    public static bool TryVerifyOperatingSystemFile(
        string? filePath,
        string expectedCommonName,
        out string failureReason)
        => TryVerifyCore(
            filePath,
            AuthenticodeRevocationMode.CacheOnly,
            certificate => HasExpectedCommonName(certificate.Subject, expectedCommonName),
            out failureReason,
            allowCatalog: true);

    private static bool TryVerifyCore(
        string? filePath,
        AuthenticodeRevocationMode revocationMode,
        Func<X509Certificate2, bool> signerPolicy,
        out string failureReason,
        bool allowCatalog = false)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !Path.IsPathFullyQualified(filePath) || !File.Exists(filePath))
        {
            failureReason = "検証対象の実行ファイルが見つかりません";
            return false;
        }

        var status = VerifyEmbeddedSignature(filePath, revocationMode, signerPolicy, out failureReason);
        if (status == TrustENoSignature && allowCatalog)
        {
            return TryVerifyCatalogSignature(filePath, revocationMode, signerPolicy, out failureReason);
        }

        return status == 0 && failureReason.Length == 0;
    }

    /// <returns>WinVerifyTrust の状態。成否は状態が 0 かつ <paramref name="failureReason"/> が空かで判定する。</returns>
    private static int VerifyEmbeddedSignature(
        string filePath,
        AuthenticodeRevocationMode revocationMode,
        Func<X509Certificate2, bool> signerPolicy,
        out string failureReason)
    {
        var pathPointer = nint.Zero;
        var fileInfoPointer = nint.Zero;
        try
        {
            pathPointer = Marshal.StringToCoTaskMemUni(filePath);
            var fileInfo = new WinTrustFileInfo
            {
                Size = (uint)Marshal.SizeOf<WinTrustFileInfo>(),
                FilePath = pathPointer,
            };
            fileInfoPointer = Marshal.AllocHGlobal(Marshal.SizeOf<WinTrustFileInfo>());
            Marshal.StructureToPtr(fileInfo, fileInfoPointer, fDeleteOld: false);

            return VerifyTrust(
                WinTrustDataChoice.File, fileInfoPointer, revocationMode, signerPolicy, out failureReason);
        }
        catch (Exception ex) when (IsVerificationFailure(ex))
        {
            failureReason = $"署名検証に失敗しました: {ex.Message}";
            return -1;
        }
        finally
        {
            if (fileInfoPointer != nint.Zero)
            {
                Marshal.FreeHGlobal(fileInfoPointer);
            }

            if (pathPointer != nint.Zero)
            {
                Marshal.FreeCoTaskMem(pathPointer);
            }
        }
    }

    private static bool TryVerifyCatalogSignature(
        string filePath,
        AuthenticodeRevocationMode revocationMode,
        Func<X509Certificate2, bool> signerPolicy,
        out string failureReason)
    {
        var catalogAdmin = nint.Zero;
        var catalogContext = nint.Zero;
        var catalogPathPointer = nint.Zero;
        var memberTagPointer = nint.Zero;
        var memberPathPointer = nint.Zero;
        var hashPointer = nint.Zero;
        var catalogInfoPointer = nint.Zero;
        try
        {
            // ハッシュ計算から検証までの間に書き換えられないよう、書き込み共有を許さず開いたままにする。
            using var file = File.OpenHandle(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (!CryptCATAdminAcquireContext2(out catalogAdmin, nint.Zero, "SHA256", nint.Zero, 0))
            {
                return FailCatalog("カタログ管理を初期化できません", out failureReason);
            }

            var hashSize = 0u;
            _ = CryptCATAdminCalcHashFromFileHandle2(catalogAdmin, file, ref hashSize, null, 0);
            if (hashSize == 0)
            {
                return FailCatalog("ファイルのハッシュ長を取得できません", out failureReason);
            }

            var hash = new byte[checked((int)hashSize)];
            if (!CryptCATAdminCalcHashFromFileHandle2(catalogAdmin, file, ref hashSize, hash, 0))
            {
                return FailCatalog("ファイルのハッシュを計算できません", out failureReason);
            }

            catalogContext = CryptCATAdminEnumCatalogFromHash(catalogAdmin, hash, hashSize, 0, nint.Zero);
            if (catalogContext == nint.Zero)
            {
                return FailCatalog("埋め込み署名がなく、該当するカタログもありません", out failureReason);
            }

            var catalog = new CatalogInfo { Size = (uint)Marshal.SizeOf<CatalogInfo>() };
            if (!CryptCATCatalogInfoFromContext(catalogContext, ref catalog, 0))
            {
                return FailCatalog("カタログ情報を取得できません", out failureReason);
            }

            catalogPathPointer = Marshal.StringToCoTaskMemUni(catalog.CatalogFile);
            memberTagPointer = Marshal.StringToCoTaskMemUni(Convert.ToHexString(hash));
            memberPathPointer = Marshal.StringToCoTaskMemUni(filePath);
            hashPointer = Marshal.AllocHGlobal(hash.Length);
            Marshal.Copy(hash, 0, hashPointer, hash.Length);
            var catalogInfo = new WinTrustCatalogInfo
            {
                Size = (uint)Marshal.SizeOf<WinTrustCatalogInfo>(),
                CatalogFilePath = catalogPathPointer,
                MemberTag = memberTagPointer,
                MemberFilePath = memberPathPointer,
                MemberFile = file.DangerousGetHandle(),
                CalculatedFileHash = hashPointer,
                CalculatedFileHashSize = hashSize,
                CatalogAdmin = catalogAdmin,
            };
            catalogInfoPointer = Marshal.AllocHGlobal(Marshal.SizeOf<WinTrustCatalogInfo>());
            Marshal.StructureToPtr(catalogInfo, catalogInfoPointer, fDeleteOld: false);

            var status = VerifyTrust(
                WinTrustDataChoice.Catalog, catalogInfoPointer, revocationMode, signerPolicy, out failureReason);
            return status == 0 && failureReason.Length == 0;
        }
        catch (Exception ex) when (IsVerificationFailure(ex) || ex is IOException or UnauthorizedAccessException)
        {
            failureReason = $"カタログ署名の検証に失敗しました: {ex.Message}";
            return false;
        }
        finally
        {
            if (catalogContext != nint.Zero)
            {
                _ = CryptCATAdminReleaseCatalogContext(catalogAdmin, catalogContext, 0);
            }

            if (catalogAdmin != nint.Zero)
            {
                _ = CryptCATAdminReleaseContext(catalogAdmin, 0);
            }

            Marshal.FreeHGlobal(catalogInfoPointer);
            Marshal.FreeHGlobal(hashPointer);
            Marshal.FreeCoTaskMem(memberPathPointer);
            Marshal.FreeCoTaskMem(memberTagPointer);
            Marshal.FreeCoTaskMem(catalogPathPointer);
        }
    }

    private static bool FailCatalog(string message, out string failureReason)
    {
        failureReason = $"{message} (Win32 {Marshal.GetLastPInvokeError()})";
        return false;
    }

    /// <summary>WinVerifyTrust を実行して署名者を確認し、検証状態を必ず閉じる。</summary>
    private static int VerifyTrust(
        WinTrustDataChoice choice,
        nint unionPointer,
        AuthenticodeRevocationMode revocationMode,
        Func<X509Certificate2, bool> signerPolicy,
        out string failureReason)
    {
        var trustData = new WinTrustData
        {
            Size = (uint)Marshal.SizeOf<WinTrustData>(),
            UiChoice = WinTrustDataUiChoice.None,
            RevocationChecks = WinTrustDataRevocationChecks.WholeChain,
            UnionChoice = choice,
            UnionInfo = unionPointer,
            StateAction = WinTrustDataStateAction.Verify,
            ProviderFlags = BuildProviderFlags(revocationMode),
        };
        try
        {
            var action = WinTrustActionGenericVerifyV2;
            var status = WinVerifyTrust(nint.Zero, ref action, ref trustData);
            if (status != 0)
            {
                failureReason = $"Authenticode 署名を検証できませんでした (0x{status:X8})";
                return status;
            }

            using var certificate = GetVerifiedSignerCertificate(trustData.StateData);
            failureReason = signerPolicy(certificate)
                ? string.Empty
                : $"署名者が想定と異なります ({certificate.Subject})";
            return status;
        }
        finally
        {
            if (trustData.StateData != nint.Zero)
            {
                trustData.StateAction = WinTrustDataStateAction.Close;
                var action = WinTrustActionGenericVerifyV2;
                _ = WinVerifyTrust(nint.Zero, ref action, ref trustData);
            }
        }
    }

    private static bool IsVerificationFailure(Exception ex) => ex is
        CryptographicException or
        ExternalException or
        ArgumentException or
        OverflowException;

    private static X509Certificate2 GetVerifiedSignerCertificate(nint stateData)
    {
        if (stateData == nint.Zero)
        {
            throw new CryptographicException("署名検証状態を取得できませんでした");
        }

        var providerData = WTHelperProvDataFromStateData(stateData);
        var signer = providerData == nint.Zero
            ? nint.Zero
            : WTHelperGetProvSignerFromChain(providerData, 0, false, 0);
        var providerCertificate = signer == nint.Zero
            ? nint.Zero
            : WTHelperGetProvCertFromChain(signer, 0);
        if (providerCertificate == nint.Zero)
        {
            throw new CryptographicException("検証済み署名者の証明書を取得できませんでした");
        }

        var provider = Marshal.PtrToStructure<CryptProviderCertificate>(providerCertificate);
        if (provider.CertificateContext == nint.Zero)
        {
            throw new CryptographicException("署名者の証明書コンテキストがありません");
        }

        var context = Marshal.PtrToStructure<CertificateContext>(provider.CertificateContext);
        if (context.EncodedCertificate == nint.Zero || context.EncodedCertificateSize == 0)
        {
            throw new CryptographicException("署名者証明書のデータが空です");
        }

        var raw = new byte[checked((int)context.EncodedCertificateSize)];
        Marshal.Copy(context.EncodedCertificate, raw, 0, raw.Length);
        return X509CertificateLoader.LoadCertificate(raw);
    }

    internal static WinTrustProviderFlags BuildProviderFlags(AuthenticodeRevocationMode mode) =>
        WinTrustProviderFlags.RevocationCheckChainExcludeRoot |
        (mode == AuthenticodeRevocationMode.CacheOnly
            ? WinTrustProviderFlags.CacheOnlyUrlRetrieval
            : WinTrustProviderFlags.None);

    internal static bool HasExpectedCommonName(string subject, string expectedCommonName)
    {
        var expected = "CN=" + expectedCommonName;
        return subject.Equals(expected, StringComparison.OrdinalIgnoreCase) ||
               subject.StartsWith(expected + ",", StringComparison.OrdinalIgnoreCase);
    }

    // 昇格対象の隣接ディレクトリに置かれた同名 DLL を読み込まない。
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("wintrust.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int WinVerifyTrust(
        nint windowHandle,
        [In] ref Guid actionId,
        [In, Out] ref WinTrustData trustData);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern nint WTHelperProvDataFromStateData(nint stateData);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern nint WTHelperGetProvSignerFromChain(
        nint providerData,
        uint signerIndex,
        [MarshalAs(UnmanagedType.Bool)] bool counterSigner,
        uint counterSignerIndex);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern nint WTHelperGetProvCertFromChain(nint signer, uint certificateIndex);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("wintrust.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptCATAdminAcquireContext2(
        out nint catalogAdmin,
        nint subsystem,
        string hashAlgorithm,
        nint strongHashPolicy,
        uint flags);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptCATAdminCalcHashFromFileHandle2(
        nint catalogAdmin,
        SafeFileHandle file,
        ref uint hashSize,
        [Out] byte[]? hash,
        uint flags);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = true)]
    private static extern nint CryptCATAdminEnumCatalogFromHash(
        nint catalogAdmin,
        [In] byte[] hash,
        uint hashSize,
        uint flags,
        nint previousCatalog);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptCATCatalogInfoFromContext(nint catalog, ref CatalogInfo info, uint flags);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("wintrust.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptCATAdminReleaseCatalogContext(nint catalogAdmin, nint catalog, uint flags);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("wintrust.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptCATAdminReleaseContext(nint catalogAdmin, uint flags);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct CatalogInfo
    {
        public uint Size;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string CatalogFile;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WinTrustCatalogInfo
    {
        public uint Size;
        public uint CatalogVersion;
        public nint CatalogFilePath;
        public nint MemberTag;
        public nint MemberFilePath;
        public nint MemberFile;
        public nint CalculatedFileHash;
        public uint CalculatedFileHashSize;
        public nint CatalogContext;
        public nint CatalogAdmin;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WinTrustFileInfo
    {
        public uint Size;
        public nint FilePath;
        public nint FileHandle;
        public nint KnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WinTrustData
    {
        public uint Size;
        public nint PolicyCallbackData;
        public nint SipClientData;
        public WinTrustDataUiChoice UiChoice;
        public WinTrustDataRevocationChecks RevocationChecks;
        public WinTrustDataChoice UnionChoice;
        public nint UnionInfo;
        public WinTrustDataStateAction StateAction;
        public nint StateData;
        public nint UrlReference;
        public WinTrustProviderFlags ProviderFlags;
        public uint UiContext;
        public nint SignatureSettings;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CryptProviderCertificate
    {
        public uint Size;
        public nint CertificateContext;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CertificateContext
    {
        public uint EncodingType;
        public nint EncodedCertificate;
        public uint EncodedCertificateSize;
        public nint CertificateInfo;
        public nint CertificateStore;
    }

    private enum WinTrustDataUiChoice : uint
    {
        None = 2,
    }

    private enum WinTrustDataRevocationChecks : uint
    {
        WholeChain = 1,
    }

    private enum WinTrustDataChoice : uint
    {
        File = 1,
        Catalog = 2,
    }

    private enum WinTrustDataStateAction : uint
    {
        Verify = 1,
        Close = 2,
    }

    [Flags]
    internal enum WinTrustProviderFlags : uint
    {
        None = 0,
        RevocationCheckChainExcludeRoot = 0x00000080,
        CacheOnlyUrlRetrieval = 0x00001000,
    }
}

public enum AuthenticodeRevocationMode
{
    Online,
    CacheOnly,
}
