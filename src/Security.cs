using System;
using System.Security.Cryptography;
using System.Text;

namespace PlayLink
{
    /// <summary>ECDH（P-256）两方密钥协商：公钥通过信令交换，私钥不出本机，用于派生端到端加密密钥。</summary>
    public static class EcdhHelper
    {
        public static CngKey NewKey(out string pubB64)
        {
            pubB64 = "";
            try
            {
                CngKeyCreationParameters p = new CngKeyCreationParameters();
                p.ExportPolicy = CngExportPolicies.AllowPlaintextExport;
                CngKey k = CngKey.Create(CngAlgorithm.ECDiffieHellmanP256, null, p);
                pubB64 = BlobToStr(k.Export(CngKeyBlobFormat.EccPublicBlob));
                return k;
            }
            catch { return null; }
        }

        public static byte[] Derive(CngKey mine, string peerPubB64)
        {
            if (mine == null || string.IsNullOrEmpty(peerPubB64)) return null;
            try
            {
                byte[] blob = StrToBlob(peerPubB64);
                using (CngKey peer = CngKey.Import(blob, CngKeyBlobFormat.EccPublicBlob))
                using (ECDiffieHellmanCng e = new ECDiffieHellmanCng(mine))
                {
                    e.KeyDerivationFunction = ECDiffieHellmanKeyDerivationFunction.Hash;
                    e.HashAlgorithm = CngAlgorithm.Sha256;
                    return e.DeriveKeyMaterial(peer);
                }
            }
            catch { return null; }
        }

        static string BlobToStr(byte[] b)
        {
            return Convert.ToBase64String(b).Replace('+', '-').Replace('/', '_').TrimEnd('=');
        }

        static byte[] StrToBlob(string s)
        {
            s = s.Replace('-', '+').Replace('_', '/');
            int pad = (4 - s.Length % 4) % 4;
            if (pad > 0) s = s.PadRight(s.Length + pad, '=');
            return Convert.FromBase64String(s);
        }
    }

    /// <summary>应用层加密：AES-256-CBC + HMAC-SHA256（先加密后认证），每条消息随机 IV。
    /// 密钥优先来自 ECDH 协商（信令交换公钥），平台不支持时回退到房间码 + 双 nonce 派生。</summary>
    public class SessionCrypto
    {
        readonly byte[] macKey;
        readonly Aes sendAes, recvAes;
        readonly HMACSHA256 sendMac, recvMac;
        readonly RandomNumberGenerator rng;
        readonly object sendLock = new object(), recvLock = new object();
        public readonly bool UsingEcdh;
        public int DecryptFailures;

        public SessionCrypto(string code, string hostNonce, string guestNonce, byte[] ecdhSecret)
        {
            UsingEcdh = ecdhSecret != null && ecdhSecret.Length > 0;
            byte[] seed = UsingEcdh
                ? ecdhSecret
                : Encoding.UTF8.GetBytes("playlink-legacy-key|" + code + "|" + hostNonce + "|" + guestNonce);
            byte[] mat;
            using (SHA512 sha = SHA512.Create()) mat = sha.ComputeHash(seed);
            byte[] encKey = new byte[32];
            macKey = new byte[32];
            Buffer.BlockCopy(mat, 0, encKey, 0, 32);
            Buffer.BlockCopy(mat, 32, macKey, 0, 32);
            sendAes = Aes.Create();
            sendAes.KeySize = 256; sendAes.Mode = CipherMode.CBC; sendAes.Padding = PaddingMode.PKCS7; sendAes.Key = encKey;
            recvAes = Aes.Create();
            recvAes.KeySize = 256; recvAes.Mode = CipherMode.CBC; recvAes.Padding = PaddingMode.PKCS7; recvAes.Key = encKey;
            sendMac = new HMACSHA256(macKey);
            recvMac = new HMACSHA256(macKey);
            rng = RandomNumberGenerator.Create();
        }

        /// <summary>加密后的线上格式：1 字节版本(1) + 16 字节 IV + 密文 + 16 字节 HMAC-SHA256 截断标签。</summary>
        public byte[] Encrypt(byte[] plain)
        {
            if (plain == null) return null;
            lock (sendLock)
            {
                try
                {
                    byte[] iv = new byte[16];
                    rng.GetBytes(iv);
                    byte[] ct;
                    using (ICryptoTransform tr = sendAes.CreateEncryptor(sendAes.Key, iv))
                        ct = tr.TransformFinalBlock(plain, 0, plain.Length);
                    byte[] outb = new byte[1 + 16 + ct.Length + 16];
                    outb[0] = 1;
                    Buffer.BlockCopy(iv, 0, outb, 1, 16);
                    Buffer.BlockCopy(ct, 0, outb, 17, ct.Length);
                    byte[] tag = sendMac.ComputeHash(outb, 0, 17 + ct.Length);
                    Buffer.BlockCopy(tag, 0, outb, 17 + ct.Length, 16);
                    return outb;
                }
                catch { return null; }
            }
        }

        public byte[] Decrypt(byte[] data, int off, int len)
        {
            if (data == null || len < 33 || off < 0 || off + len > data.Length || data[off] != 1) return null;
            int ctLen = len - 33;
            if (ctLen <= 0 || (ctLen % 16) != 0) return null;
            lock (recvLock)
            {
                try
                {
                    byte[] tag = recvMac.ComputeHash(data, off, 17 + ctLen);
                    int diff = 0;
                    for (int i = 0; i < 16; i++) diff |= tag[i] ^ data[off + 17 + ctLen + i];
                    if (diff != 0) { DecryptFailures++; return null; }
                    byte[] iv = new byte[16];
                    Buffer.BlockCopy(data, off + 1, iv, 0, 16);
                    using (ICryptoTransform tr = recvAes.CreateDecryptor(recvAes.Key, iv))
                        return tr.TransformFinalBlock(data, off + 17, ctLen);
                }
                catch { DecryptFailures++; return null; }
            }
        }

        public byte[] Decrypt(byte[] data)
        {
            return Decrypt(data, 0, data == null ? 0 : data.Length);
        }
    }
}