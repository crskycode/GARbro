using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using GameRes;
using GameRes.Formats.KiriKiri;
using GameRes.Formats.Lucifen;

namespace GARbro.GUI
{
    internal static class UpdateDatabase
    {
        const string Name = "Formats.dat";
        const string Previous = ".previous";
        // Room for the 16 MiB codec limit, worst-case LZ4 overhead and header.
        const int MaxFileSize = 17 * 1024 * 1024;

        // Called after the bundled database has been loaded. Never repair or
        // rewrite files at startup. The same open handle is used for both reads.
        public static void LoadLocal (string directory)
        {
            var catalog = FormatCatalog.Instance;
            if (catalog.CurrentSchemeVersion <= 0)
                return;
            var active = Path.Combine (directory, Name);
            foreach (var path in new[] { active, active + Previous })
            {
                if (!File.Exists (path))
                    continue;
                try
                {
                    using var file = File.OpenRead (path);
                    var candidate = SchemeCodec.ReadDatabase (file);
                    if (candidate.Version <= catalog.CurrentSchemeVersion)
                        continue;
                    Validate (candidate);
                    file.Position = 0;
                    catalog.DeserializeScheme (file);
                    return;
                }
                catch (Exception ex)
                {
                    Trace.WriteLine ($"Ignoring local database '{path}': {ex.Message}", "GARbro.GUI");
                }
            }
        }

        // P5 has no approved feed. These pins must come from a separately
        // trusted release, never from the download or the legacy XML endpoint.
        internal sealed record ApprovedRelease (Uri Source, int Version, string Sha256);

        internal static void Install (string directory, ApprovedRelease release, Uri responseUri, Stream payload)
        {
            if (!release.Source.IsAbsoluteUri || release.Source.Scheme != Uri.UriSchemeHttps ||
                release.Source.UserInfo.Length != 0 || release.Source.Fragment.Length != 0 ||
                !responseUri.IsAbsoluteUri || release.Source.AbsoluteUri != responseUri.AbsoluteUri)
                throw new InvalidDataException ("Unexpected database source.");
            if (release.Version <= FormatCatalog.Instance.CurrentSchemeVersion)
                throw new InvalidDataException ("Stale database update.");

            Directory.CreateDirectory (directory);
            var active = Path.Combine (directory, Name);
            // Serialize competing publishers, including two application instances.
            using var gate = new FileStream (active + ".lock", FileMode.OpenOrCreate, FileAccess.Write,
                                            FileShare.None, 1, FileOptions.DeleteOnClose);
            var temp = Path.Combine (directory, Path.GetRandomFileName());
            var file = new FileStream (temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
            try
            {
                using (file)
                {
                    byte[] buffer = new byte[64 * 1024];
                    int count;
                    while ((count = payload.Read (buffer, 0, buffer.Length)) != 0)
                    {
                        if (file.Length + count > MaxFileSize)
                            throw new InvalidDataException ("Oversized database update.");
                        file.Write (buffer, 0, count);
                    }
                    file.Flush (flushToDisk: true);
                    file.Position = 0;
                    if (!Convert.ToHexString (SHA256.HashData (file)).Equals (release.Sha256, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException ("Database digest mismatch.");
                    file.Position = 0;
                    var candidate = SchemeCodec.ReadDatabase (file);
                    if (candidate.Version != release.Version)
                        throw new InvalidDataException ("Database release version mismatch.");
                    Validate (candidate);

                    // The live catalog may predate another successful install.
                    var latest = File.Exists (active) ? active : active + Previous;
                    if (File.Exists (latest))
                    {
                        using var existing = File.OpenRead (latest);
                        CheckCoverage (candidate, SchemeCodec.ReadDatabase (existing));
                    }
                }
                // Do not change running plugins. The database takes effect on restart.
                if (File.Exists (active))
                    File.Replace (temp, active, active + Previous);
                else
                    File.Move (temp, active);
            }
            finally
            {
                File.Delete (temp);
            }
        }

        static void Validate (SchemeDataBase candidate)
        {
            var catalog = FormatCatalog.Instance;
            using var bundled = File.OpenRead (Path.Combine (catalog.DataDirectory, Name));
            CheckCoverage (candidate, SchemeCodec.ReadDatabase (bundled));
            var formats = catalog.Formats.Where (f => f.Scheme != null).ToDictionary (f => f.Tag);
            if (formats.Count != candidate.SchemeMap.Count ||
                candidate.SchemeMap.Any (p => !formats.TryGetValue (p.Key, out var f) || f.Scheme.GetType() != p.Value.GetType()))
                throw new InvalidDataException ("Database does not match the installed plugins.");
        }

        // Trial updates may add mappings, but not silently drop existing ones.
        static void CheckCoverage (SchemeDataBase next, SchemeDataBase current)
        {
            if (next.Version <= current.Version ||
                current.SchemeMap.Keys.Any (tag => !next.SchemeMap.ContainsKey (tag)) ||
                next.GameMap == null || !next.GameMap.Comparer.Equals (current.GameMap.Comparer) ||
                current.GameMap.Keys.Any (key => !next.GameMap.ContainsKey (key)) ||
                next.GameMap.Values.Any (string.IsNullOrEmpty) ||
                next.SchemeMap["XP3"] is not Xp3Scheme xp3 || xp3.KnownSchemes == null ||
                xp3.KnownSchemes.Values.Any (value => value == null) ||
                ((Xp3Scheme)current.SchemeMap["XP3"]).KnownSchemes.Keys.Any (key => !xp3.KnownSchemes.ContainsKey (key)))
                throw new InvalidDataException ("Incomplete or stale database.");

            // LpkOpener.Scheme enumerates KnownSchemes during assignment. Reject
            // an absent table before any plugin receives its new scheme.
            if (next.SchemeMap["LPK"] is not LpkScheme lpk || lpk.KnownSchemes == null || lpk.KnownKeys == null)
                throw new InvalidDataException ("Incomplete LPK mappings.");
        }
    }
}
