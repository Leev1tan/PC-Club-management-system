using System;
using System.IO;
using System.IO.Compression;

namespace Cms.Setup.Core;

/// <summary>
/// Unpacks the embedded payload.zip (agent\, launcher\ and install-client.ps1; or server\ and install-server.ps1) into a
/// NEW folder that the setup made for this run. An entry that would land outside that folder ("..\", an absolute path)
/// stops the unpack: the zip is part of the setup, so such an entry means a broken or changed file.
/// </summary>
public static class Payload
{
    public static void Extract(Stream zip, string destination)
    {
        var root = Path.GetFullPath(destination);
        if (Directory.Exists(root) || File.Exists(root)) throw new IOException("The folder for the setup files exists already: " + root);
        var prefix = root.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal) ? root : root + Path.DirectorySeparatorChar;

        using var archive = new ZipArchive(zip, ZipArchiveMode.Read, leaveOpen: true);
        foreach (var entry in archive.Entries) // check all entries before the first file is written
        {
            var name = entry.FullName.Replace('\\', '/');
            if (name.StartsWith("/", StringComparison.Ordinal) || name.IndexOf(':') >= 0) throw new InvalidDataException("The setup payload has an absolute path: " + entry.FullName);
            var full = Path.GetFullPath(Path.Combine(root, name));
            if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && !string.Equals(full + Path.DirectorySeparatorChar, prefix, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The setup payload has a path outside its folder: " + entry.FullName);
        }

        Directory.CreateDirectory(root);
        foreach (var entry in archive.Entries)
        {
            var full = Path.GetFullPath(Path.Combine(root, entry.FullName.Replace('\\', '/')));
            if (entry.FullName.EndsWith("/", StringComparison.Ordinal) || entry.FullName.EndsWith("\\", StringComparison.Ordinal))
            {
                Directory.CreateDirectory(full);
                continue;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            using var source = entry.Open();
            using var target = new FileStream(full, FileMode.CreateNew, FileAccess.Write);
            source.CopyTo(target);
        }
    }
}
