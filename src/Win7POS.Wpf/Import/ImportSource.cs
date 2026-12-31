using System;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using Win7POS.Wpf.Localization;

namespace Win7POS.Wpf.Import
{
    internal sealed class ImportSource
    {
        private readonly string _path;
        private readonly byte[] _digest;

        private ImportSource(string path, byte[] digest) { _path = path; _digest = digest; }

        internal static FileStream Capture(string path, CancellationToken token, out ImportSource source)
        {
            path = Path.GetFullPath(path);
            var stream = Open(path);
            try
            {
                source = new ImportSource(path, Digest(stream, token));
                return stream;
            }
            catch { stream.Dispose(); throw; }
        }

        private static FileStream Open(string path) => new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);

        private static byte[] Digest(Stream stream, CancellationToken token)
        {
            using (var hash = SHA256.Create())
            {
                var buffer = new byte[65536];
                int n;
                while ((n = stream.Read(buffer, 0, buffer.Length)) != 0)
                {
                    token.ThrowIfCancellationRequested();
                    hash.TransformBlock(buffer, 0, n, buffer, 0);
                }
                hash.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                return hash.Hash;
            }
        }

        internal bool Matches(ImportSource other) =>
            other != null && string.Equals(_path, other._path, StringComparison.OrdinalIgnoreCase) &&
            System.Linq.Enumerable.SequenceEqual(_digest, other._digest);

        internal FileStream Verify(CancellationToken token)
        {
            var stream = Open(_path);
            try
            {
                if (!System.Linq.Enumerable.SequenceEqual(_digest, Digest(stream, token)))
                    throw new InvalidOperationException(PosLocalization.T("import.previewStale"));
                return stream;
            }
            catch { stream.Dispose(); throw; }
        }
    }
}
