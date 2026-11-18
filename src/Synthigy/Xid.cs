using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;

namespace Synthigy
{
    public static class Xid
    {
        const string Alphabet = "123456789ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz";

        /// <summary>A fresh 22-character xid, minted the way the engine mints one, for knowing an id before the write.</summary>
        public static string New()
        {
            var b = new byte[16];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(b);
            b[6] = (byte)((b[6] & 0x0f) | 0x40);
            b[8] = (byte)((b[8] & 0x3f) | 0x80);
            return Encode(b);
        }

        internal static string Encode(byte[] bytes)
        {
            var digits = new List<int> { 0 };
            foreach (var by in bytes)
            {
                var carry = (int)by;
                for (var i = 0; i < digits.Count; i++)
                {
                    var x = digits[i] * 256 + carry;
                    digits[i] = x % 58;
                    carry = x / 58;
                }
                while (carry > 0)
                {
                    digits.Add(carry % 58);
                    carry /= 58;
                }
            }
            var sb = new StringBuilder(22);
            for (var i = 22 - digits.Count; i > 0; i--) sb.Append('1');
            for (var i = digits.Count - 1; i >= 0; i--) sb.Append(Alphabet[digits[i]]);
            return sb.ToString();
        }
    }
}
