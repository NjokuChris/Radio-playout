using System.Runtime.InteropServices;
using System.Text;

namespace KrystalPlayout.Data;

/// <summary>
/// Encrypts sensitive local settings (RTMS bearer tokens, API access keys) at rest
/// using native Windows DPAPI (crypt32.dll) with transparent legacy plaintext fallback.
/// </summary>
public static class SecretProtection
{
    private const string Prefix = "DPAPI:";

    public static bool IsSensitiveKey(string key) =>
        key.Equals("RtmsApiKey", StringComparison.OrdinalIgnoreCase) ||
        key.Equals("ApiKey", StringComparison.OrdinalIgnoreCase) ||
        key.Equals("ApiAccessKey", StringComparison.OrdinalIgnoreCase);

    public static string Protect(string plaintext)
    {
        if (string.IsNullOrEmpty(plaintext)) return string.Empty;
        if (plaintext.StartsWith(Prefix, StringComparison.Ordinal)) return plaintext;
        if (!OperatingSystem.IsWindows()) return plaintext;

        try
        {
            byte[] input = Encoding.UTF8.GetBytes(plaintext);
            byte[] protectedBytes = ProtectWindows(input);
            return Prefix + Convert.ToBase64String(protectedBytes);
        }
        catch
        {
            return plaintext;
        }
    }

    public static string Unprotect(string? stored)
    {
        if (string.IsNullOrEmpty(stored)) return string.Empty;
        if (!stored.StartsWith(Prefix, StringComparison.Ordinal)) return stored;
        if (!OperatingSystem.IsWindows()) return stored;

        try
        {
            byte[] cipher = Convert.FromBase64String(stored[Prefix.Length..]);
            byte[] plain = UnprotectWindows(cipher);
            return Encoding.UTF8.GetString(plain);
        }
        catch
        {
            return string.Empty;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DATA_BLOB
    {
        public int cbData;
        public nint pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(
        ref DATA_BLOB pDataIn,
        string? szDataDescr,
        nint pOptionalEntropy,
        nint pvReserved,
        nint pPromptStruct,
        int dwFlags,
        out DATA_BLOB pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptUnprotectData(
        ref DATA_BLOB pDataIn,
        nint ppszDataDescr,
        nint pOptionalEntropy,
        nint pvReserved,
        nint pPromptStruct,
        int dwFlags,
        out DATA_BLOB pDataOut);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint LocalFree(nint hMem);

    private static byte[] ProtectWindows(byte[] plainBytes)
    {
        DATA_BLOB inBlob = default;
        DATA_BLOB outBlob = default;
        try
        {
            inBlob.cbData = plainBytes.Length;
            inBlob.pbData = Marshal.AllocHGlobal(plainBytes.Length);
            Marshal.Copy(plainBytes, 0, inBlob.pbData, plainBytes.Length);

            // CRYPTPROTECT_UI_FORBIDDEN = 0x1
            if (!CryptProtectData(ref inBlob, "KrystalPlayoutSecret", nint.Zero, nint.Zero, nint.Zero, 0x1, out outBlob))
                throw new InvalidOperationException($"DPAPI CryptProtectData failed (Win32 {Marshal.GetLastWin32Error()}).");

            byte[] result = new byte[outBlob.cbData];
            Marshal.Copy(outBlob.pbData, result, 0, outBlob.cbData);
            return result;
        }
        finally
        {
            if (inBlob.pbData != nint.Zero) Marshal.FreeHGlobal(inBlob.pbData);
            if (outBlob.pbData != nint.Zero) LocalFree(outBlob.pbData);
        }
    }

    private static byte[] UnprotectWindows(byte[] cipherBytes)
    {
        DATA_BLOB inBlob = default;
        DATA_BLOB outBlob = default;
        try
        {
            inBlob.cbData = cipherBytes.Length;
            inBlob.pbData = Marshal.AllocHGlobal(cipherBytes.Length);
            Marshal.Copy(cipherBytes, 0, inBlob.pbData, cipherBytes.Length);

            if (!CryptUnprotectData(ref inBlob, nint.Zero, nint.Zero, nint.Zero, nint.Zero, 0x1, out outBlob))
                throw new InvalidOperationException($"DPAPI CryptUnprotectData failed (Win32 {Marshal.GetLastWin32Error()}).");

            byte[] result = new byte[outBlob.cbData];
            Marshal.Copy(outBlob.pbData, result, 0, outBlob.cbData);
            return result;
        }
        finally
        {
            if (inBlob.pbData != nint.Zero) Marshal.FreeHGlobal(inBlob.pbData);
            if (outBlob.pbData != nint.Zero) LocalFree(outBlob.pbData);
        }
    }
}
