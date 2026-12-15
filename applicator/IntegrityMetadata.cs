using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace Purify
{
    // BrowserEngine (browserengine.dll) verifies resources\app.asar, resources\core.asar and
    // resources\video_player.asar against resources\version. The metadata is not an Authenticode
    // signature: the outer record is DES-ECB with a fixed product key, and the inner record is
    // DES-ECB keyed by a folded MD5 of the three active archives. Rebuilding the metadata after
    // our documented core patch keeps the native consistency check green without modifying
    // browserengine.dll or hiding its prompt window.
    internal static class IntegrityMetadata
    {
        internal const string VersionRelative = @"module\BrowserEngine\resources\version";
        internal const string VideoPlayerRelative = @"module\BrowserEngine\resources\video_player.asar";
        private const string VersionBackupRelative = @"nd_purify\backup\version.orig";
        private static readonly byte[] OuterKey = Encoding.ASCII.GetBytes("netdisk\0");
        private static readonly string[] HashedFiles = { "app.asar", "core.asar", "video_player.asar" };

        // Minimal valid empty Electron ASAR archive. It replaces video_player.asar only while
        // that optional component is removed; the original archive stays in nd_purify\removed.
        internal static readonly byte[] VideoPlaceholder = {
            0x04, 0x00, 0x00, 0x00, 0x14, 0x00, 0x00, 0x00, 0x10, 0x00, 0x00, 0x00, 0x0c, 0x00, 0x00, 0x00,
            0x7b, 0x22, 0x66, 0x69, 0x6c, 0x65, 0x73, 0x22, 0x3a, 0x7b, 0x7d, 0x7d
        };

        internal static bool IsVideoPlayer(string relative)
        {
            return string.Equals(relative, VideoPlayerRelative, StringComparison.OrdinalIgnoreCase);
        }

        internal static bool HasMetadata(ClientDirectory client)
        {
            return File.Exists(client.Under(VersionRelative));
        }

        internal static bool IsVideoPlaceholder(string path)
        {
            try
            {
                if (!File.Exists(path)) return false;
                var info = new FileInfo(path);
                if (info.Length != VideoPlaceholder.Length) return false;
                byte[] bytes = File.ReadAllBytes(path);
                for (int i = 0; i < bytes.Length; i++)
                    if (bytes[i] != VideoPlaceholder[i]) return false;
                return true;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        internal static void WriteVideoPlaceholder(string path)
        {
            string staged = path + ".purify-" + Guid.NewGuid().ToString("N");
            try
            {
                File.WriteAllBytes(staged, VideoPlaceholder);
                if (File.Exists(path)) File.Replace(staged, path, null);
                else File.Move(staged, path);
            }
            finally { if (File.Exists(staged)) File.Delete(staged); }
        }

        private static byte[] Des(byte[] data, byte[] key, bool encrypt)
        {
            if (data.Length % 8 != 0)
                throw new InvalidDataException("完整性元数据长度不是 8 字节的倍数。");
            using (var des = new DESCryptoServiceProvider())
            {
                des.Key = key;
                des.IV = new byte[8];
                des.Mode = CipherMode.ECB;
                des.Padding = PaddingMode.None;
                using (var transform = encrypt ? des.CreateEncryptor() : des.CreateDecryptor())
                    return transform.TransformFinalBlock(data, 0, data.Length);
            }
        }

        private static string OuterJson(byte[] raw, out byte[] outerPlain)
        {
            outerPlain = Des(raw, OuterKey, false);
            int end = Array.IndexOf(outerPlain, (byte)0);
            if (end <= 0)
                throw new InvalidDataException("无法识别 BrowserEngine 完整性元数据。");
            return Encoding.UTF8.GetString(outerPlain, 0, end);
        }

        private static byte[] FoldedKey(ClientDirectory client)
        {
            string resources = Path.GetDirectoryName(client.Under(VersionRelative));
            using (var md5 = MD5.Create())
            {
                foreach (string name in HashedFiles)
                {
                    string path = Path.Combine(resources, name);
                    if (!File.Exists(path))
                        throw new FileNotFoundException("完整性校验所需的文件不存在：" + name, path);
                    using (var stream = File.OpenRead(path))
                    {
                        var buffer = new byte[1024 * 1024];
                        int count;
                        while ((count = stream.Read(buffer, 0, buffer.Length)) != 0)
                            md5.TransformBlock(buffer, 0, count, null, 0);
                    }
                }
                md5.TransformFinalBlock(new byte[0], 0, 0);
                byte[] digest = md5.Hash;
                var key = new byte[8];
                for (int i = 0; i < 8; i++) key[i] = (byte)(digest[i] ^ digest[i + 8]);
                return key;
            }
        }

        internal static bool Verify(ClientDirectory client, byte[] raw)
        {
            try
            {
                byte[] outer;
                string json = OuterJson(raw, out outer);
                int tailStart = Encoding.UTF8.GetByteCount(json) + 1;
                int cipherLength = ((tailStart + 7) / 8) * 8;
                if (tailStart + cipherLength > outer.Length) return false;
                var cipher = new byte[cipherLength];
                Array.Copy(outer, tailStart, cipher, 0, cipherLength);
                byte[] inner = Des(cipher, FoldedKey(client), false);
                int end = Array.IndexOf(inner, (byte)0);
                return end == Encoding.UTF8.GetByteCount(json) && Encoding.UTF8.GetString(inner, 0, end) == json;
            }
            catch (CryptographicException) { return false; }
            catch (InvalidDataException) { return false; }
        }

        // Rebuild resources\version for the current active archives. The original metadata is
        // backed up once so Restore can put the official file back byte-for-byte.
        internal static bool Regenerate(ClientState state, Manifest record, Action<string> log)
        {
            var client = state.Client;
            string version = client.Under(VersionRelative);
            string backup = client.Under(VersionBackupRelative);
            if (!File.Exists(version))
            {
                log("当前构建没有 BrowserEngine 完整性元数据，跳过元数据重建。");
                return true;
            }
            try
            {
                byte[] current = File.ReadAllBytes(version);
                byte[] original = null;
                if (File.Exists(backup))
                {
                    byte[] candidate = File.ReadAllBytes(backup);
                    string candidateSha = Formats.Sha(candidate, 0, candidate.Length);
                    string expected = record.integrityOriginalSha256;
                    bool trusted = string.IsNullOrEmpty(expected) || candidateSha == expected ||
                        (!record.integrityMetadataPatched && expected == Formats.Sha(current, 0, current.Length));
                    if (trusted)
                    {
                        original = candidate;
                        // Recover a legacy/partially written manifest that lost the flag or hash.
                        record.integrityOriginalSha256 = candidateSha;
                    }
                    else
                        log("原版完整性元数据备份校验失败，将按当前元数据重建。");
                }
                if (original == null) original = current;
                byte[] outer;
                string json = OuterJson(original, out outer);
                if (!record.integrityMetadataPatched)
                {
                    Directory.CreateDirectory(client.Backup);
                    if (!File.Exists(backup)) ClientState.SwapCopy(version, backup);
                    if (string.IsNullOrEmpty(record.integrityOriginalSha256))
                        record.integrityOriginalSha256 = Formats.Sha(original, 0, original.Length);
                }
                byte[] jsonBytes = Encoding.UTF8.GetBytes(json);
                var innerPlain = new List<byte>(jsonBytes);
                innerPlain.Add(0);
                while (innerPlain.Count % 8 != 0) innerPlain.Add(0);
                byte[] innerCipher = Des(innerPlain.ToArray(), FoldedKey(client), true);
                var plain = new List<byte>(jsonBytes);
                plain.Add(0);
                plain.AddRange(innerCipher);
                while (plain.Count % 8 != 0) plain.Add(0);
                byte[] rebuilt = Des(plain.ToArray(), OuterKey, true);
                string staged = version + ".purify-" + Guid.NewGuid().ToString("N");
                try
                {
                    File.WriteAllBytes(staged, rebuilt);
                    File.Replace(staged, version, null);
                }
                finally { if (File.Exists(staged)) File.Delete(staged); }
                record.integrityMetadataPatched = true;
                record.integrityPatchedSha256 = Formats.Sha(rebuilt, 0, rebuilt.Length);
                state.Save(record);
                log("已更新 BrowserEngine 完整性元数据。");
                return true;
            }
            catch (IOException ex) { log("完整性元数据更新失败：" + ex.Message); }
            catch (UnauthorizedAccessException ex) { log("完整性元数据更新失败：" + ex.Message); }
            catch (CryptographicException ex) { log("完整性元数据更新失败：" + ex.Message); }
            catch (InvalidDataException ex) { log("完整性元数据更新失败：" + ex.Message); }
            return false;
        }

        internal static bool Restore(ClientState state, Manifest record, Action<string> log)
        {
            var client = state.Client;
            string version = client.Under(VersionRelative);
            string backup = client.Under(VersionBackupRelative);
            if (!record.integrityMetadataPatched)
                return true;
            try
            {
                if (!File.Exists(backup))
                {
                    log("原版完整性元数据备份缺失，将按当前文件重建元数据并保留备份记录。");
                    Regenerate(state, record, log);
                    return false;
                }
                byte[] original = File.ReadAllBytes(backup);
                if (!string.IsNullOrEmpty(record.integrityOriginalSha256) &&
                    Formats.Sha(original, 0, original.Length) != record.integrityOriginalSha256)
                {
                    log("原版完整性元数据备份校验失败，将按当前文件重建元数据并保留备份记录。");
                    Regenerate(state, record, log);
                    return false;
                }
                // If the active archives no longer match the official metadata (for example a
                // component is still held by another process), keep the client bootable by
                // rebuilding metadata for the actual state and retaining the backup.
                ClientState.SwapCopy(backup, version);
                if (Verify(client, File.ReadAllBytes(version)))
                {
                    record.integrityMetadataPatched = false;
                    record.integrityPatchedSha256 = null;
                    state.Save(record);
                    log("已还原 BrowserEngine 完整性元数据。");
                    return true;
                }
                log("当前组件状态仍与原版元数据不一致，将保留原版备份并为现有文件重建元数据。");
                record.integrityMetadataPatched = true;
                return Regenerate(state, record, log);
            }
            catch (IOException ex) { log("完整性元数据还原失败：" + ex.Message); }
            catch (UnauthorizedAccessException ex) { log("完整性元数据还原失败：" + ex.Message); }
            catch (CryptographicException ex) { log("完整性元数据还原失败：" + ex.Message); }
            catch (InvalidDataException ex) { log("完整性元数据还原失败：" + ex.Message); }
            return false;
        }
    }
}
