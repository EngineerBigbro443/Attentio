// Ports the same HS256 JWT your generate_jwt.py produced, but generated
// in-process so the teacher never has to run a separate script or paste
// a token anywhere. Same payload shape Zoom's Meeting SDK expects:
// {appKey, iat, exp, tokenExp} signed with HMAC-SHA256 using the SDK secret.
using System;
using System.Security.Cryptography;
using System.Text;

namespace Attentio
{
    internal static class JwtGenerator
    {
        public static string Generate(string sdkKey, string sdkSecret, int validForSeconds = 2 * 60 * 60)
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            long exp = now + validForSeconds;

            string header = "{\"alg\":\"HS256\",\"typ\":\"JWT\"}";
            string payload = "{"
                + "\"appKey\":\"" + EscapeJson(sdkKey) + "\","
                + "\"iat\":" + now + ","
                + "\"exp\":" + exp + ","
                + "\"tokenExp\":" + exp
                + "}";

            string headerB64 = Base64UrlEncode(Encoding.UTF8.GetBytes(header));
            string payloadB64 = Base64UrlEncode(Encoding.UTF8.GetBytes(payload));
            string signingInput = headerB64 + "." + payloadB64;

            using (var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(sdkSecret)))
            {
                byte[] signature = hmac.ComputeHash(Encoding.UTF8.GetBytes(signingInput));
                string signatureB64 = Base64UrlEncode(signature);
                return signingInput + "." + signatureB64;
            }
        }

        private static string EscapeJson(string s) => s.Replace("\\", "\\\\").Replace("\"", "\\\"");

        private static string Base64UrlEncode(byte[] bytes)
        {
            return Convert.ToBase64String(bytes)
                .TrimEnd('=')
                .Replace('+', '-')
                .Replace('/', '_');
        }
    }
}
