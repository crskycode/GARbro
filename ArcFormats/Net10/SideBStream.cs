using System.IO;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Crypto.Engines;
using Org.BouncyCastle.Crypto.IO;
using Org.BouncyCastle.Crypto.Modes;
using Org.BouncyCastle.Crypto.Parameters;

namespace GameRes.Formats.AttacheCase
{
    internal static class SideBStream
    {
        public static Stream Open (Stream input, byte[] key, byte[] iv)
        {
            // Side-B uses 256-bit *blocks*. AES is not compatible. As in
            // PaddingMode.Zeros, leave trailing zero bytes to the payload reader.
            var cipher = new BufferedBlockCipher (new CbcBlockCipher (new RijndaelEngine (256)));
            cipher.Init (false, new ParametersWithIV (new KeyParameter (key), iv));
            return new CipherStream (input, cipher, null);
        }
    }
}
