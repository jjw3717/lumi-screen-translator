using System;
using System.Security.Cryptography;
using System.Text;

namespace Lumi
{
    // API 키·GitHub 토큰을 settings.txt 에 그냥 글자로 두지 않고 Windows 암호화(DPAPI, 현재 사용자)로 잠가 저장한다.
    // - 같은 PC·같은 Windows 계정에서만 풀린다. 폴더를 다른 PC로 복사하면 키는 비어 있게 되므로 다시 넣어야 한다.
    // - 예전 버전이 그냥 글자로 저장한 값도 그대로 읽고, 다음 저장 때 암호화로 바뀐다.
    internal static class SecretStore
    {
        private const string Prefix = "dpapi:";
        private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Lumi.Overlay.SecretStore.v1");

        internal static string Protect(string plain)
        {
            if (string.IsNullOrEmpty(plain)) return "";
            try
            {
                byte[] data = Encoding.UTF8.GetBytes(plain);
                byte[] sealedBytes = ProtectedData.Protect(data, Entropy, DataProtectionScope.CurrentUser);
                return Prefix + Convert.ToBase64String(sealedBytes);
            }
            catch
            {
                // 암호화를 못 하는 환경이면 저장하지 않는다 (그냥 글자로 남기지 않음)
                return "";
            }
        }

        internal static string Unprotect(string stored)
        {
            if (string.IsNullOrEmpty(stored)) return "";
            string value = stored.Trim();
            if (!value.StartsWith(Prefix, StringComparison.Ordinal)) return value; // 예전 버전의 그냥 글자
            try
            {
                byte[] sealedBytes = Convert.FromBase64String(value.Substring(Prefix.Length));
                byte[] data = ProtectedData.Unprotect(sealedBytes, Entropy, DataProtectionScope.CurrentUser);
                return Encoding.UTF8.GetString(data);
            }
            catch
            {
                // 다른 PC·다른 계정에서 만든 값이면 풀 수 없다 → 빈 값 (다시 입력해야 함)
                return "";
            }
        }

        internal static bool IsProtected(string stored)
        {
            return !string.IsNullOrEmpty(stored) && stored.Trim().StartsWith(Prefix, StringComparison.Ordinal);
        }
    }
}
