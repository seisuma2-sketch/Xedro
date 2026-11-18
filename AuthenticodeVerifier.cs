using System;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace _1210M14R10;

/// <summary>Authenticode の検証結果。Valid = 有効な署名、Certificate = 署名者の証明書 (Valid の時だけ)、Error = WinVerifyTrust の戻り値。</summary>
internal readonly record struct AuthenticodeResult(bool Valid, X509Certificate2? Certificate, int Error);

/// <summary>
/// 実行ファイルの Authenticode 署名を WinVerifyTrust (WINTRUST_ACTION_GENERIC_VERIFY_V2) で検証し、署名者の証明書を取り出す
/// (2026-11-09 セキュリティ修正 V-04。外部プロセス (signtool 等) は使わない)。失効の確認はネットワークへ出ない。
/// X509Certificate.CreateFromSignedFile は .NET 9 以降で旧形式 (SYSLIB0057) のため使わず、WinVerifyTrust の状態データから
/// 署名者の証明書 (DER) を読み、X509CertificateLoader で読み込む。
/// </summary>
internal static class AuthenticodeVerifier
{
    /// <summary>ファイルの署名を検証する。署名が無い / 無効なら Valid = false。</summary>
    public static unsafe AuthenticodeResult Verify(string path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return new AuthenticodeResult(false, null, -1);
        }

        Guid action = NativeMethods.WINTRUST_ACTION_GENERIC_VERIFY_V2;
        fixed (char* file = path)
        {
            var fileInfo = new NativeMethods.WINTRUST_FILE_INFO
            {
                cbStruct = (uint)sizeof(NativeMethods.WINTRUST_FILE_INFO),
                pcwszFilePath = (IntPtr)file,
            };
            var data = new NativeMethods.WINTRUST_DATA
            {
                cbStruct = (uint)sizeof(NativeMethods.WINTRUST_DATA),
                dwUIChoice = NativeMethods.WTD_UI_NONE,
                fdwRevocationChecks = NativeMethods.WTD_REVOKE_NONE,
                dwUnionChoice = NativeMethods.WTD_CHOICE_FILE,
                pFile = (IntPtr)(&fileInfo),
                dwStateAction = NativeMethods.WTD_STATEACTION_VERIFY,
                dwProvFlags = NativeMethods.WTD_CACHE_ONLY_URL_RETRIEVAL,
                dwUIContext = NativeMethods.WTD_UICONTEXT_EXECUTE,
            };

            int status = NativeMethods.WinVerifyTrust(IntPtr.Zero, ref action, ref data);
            try
            {
                if (status != 0)
                {
                    return new AuthenticodeResult(false, null, status);
                }

                X509Certificate2? certificate = ReadSignerCertificate(data.hWVTStateData);
                return certificate != null
                    ? new AuthenticodeResult(true, certificate, 0)
                    : new AuthenticodeResult(false, null, -2);
            }
            finally
            {
                // 状態データは必ず解放する (検証に失敗した場合も)。
                data.dwStateAction = NativeMethods.WTD_STATEACTION_CLOSE;
                _ = NativeMethods.WinVerifyTrust(IntPtr.Zero, ref action, ref data);
            }
        }
    }

    /// <summary>2 つの署名者の証明書が同じ発行者 (同じ公開鍵と主体者) か。</summary>
    public static bool SameSigner(X509Certificate2 a, X509Certificate2 b)
    {
        return string.Equals(a.Subject, b.Subject, StringComparison.Ordinal) &&
               CryptographicOperations.FixedTimeEquals(a.GetPublicKey(), b.GetPublicKey());
    }

    /// <summary>WinVerifyTrust の状態データから、最初の署名者の証明書 (チェーンの先頭) を読む。読めなければ null。</summary>
    private static X509Certificate2? ReadSignerCertificate(IntPtr stateData)
    {
        if (stateData == IntPtr.Zero)
        {
            return null;
        }

        IntPtr provider = NativeMethods.WTHelperProvDataFromStateData(stateData);
        if (provider == IntPtr.Zero)
        {
            return null;
        }

        IntPtr signerPointer = NativeMethods.WTHelperGetProvSignerFromChain(provider, 0, false, 0);
        if (signerPointer == IntPtr.Zero)
        {
            return null;
        }

        var signer = Marshal.PtrToStructure<NativeMethods.CRYPT_PROVIDER_SGNR>(signerPointer);
        if (signer.csCertChain == 0 || signer.pasCertChain == IntPtr.Zero)
        {
            return null;
        }

        var leaf = Marshal.PtrToStructure<NativeMethods.CRYPT_PROVIDER_CERT>(signer.pasCertChain);
        if (leaf.pCert == IntPtr.Zero)
        {
            return null;
        }

        var context = Marshal.PtrToStructure<NativeMethods.CERT_CONTEXT>(leaf.pCert);
        if (context.pbCertEncoded == IntPtr.Zero || context.cbCertEncoded == 0 || context.cbCertEncoded > 1024 * 1024)
        {
            return null;
        }

        byte[] encoded = new byte[context.cbCertEncoded];
        Marshal.Copy(context.pbCertEncoded, encoded, 0, encoded.Length);
        try
        {
            return X509CertificateLoader.LoadCertificate(encoded);
        }
        catch (CryptographicException)
        {
            return null;
        }
    }
}
