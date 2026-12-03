using System;
using System.IO;
using System.Threading;
using FramePlayer.Core.Models;

namespace FramePlayer.Services
{
    // The caller owns the sibling until the child exits. Killing the child therefore
    // cannot publish a partial file or prevent the caller from cleaning up its work.
    internal sealed class ExportOutputFile : IDisposable
    {
        private readonly string _destination;
        private readonly (long Length, DateTime LastWriteUtc)? _approvedFile;
        private readonly bool _ownsFile;
        private bool _committed;

        internal ExportOutputFile(string destination, ExportOutputOptions options)
        {
            _destination = Path.GetFullPath(destination);
            var directory = Path.GetDirectoryName(_destination);
            if (string.IsNullOrEmpty(directory) || string.IsNullOrEmpty(Path.GetFileName(_destination)))
            {
                throw new IOException("The export destination must name a file.");
            }

            Reservation = options.Reservation ?? Guid.NewGuid();
            TemporaryPath = Path.Combine(directory,
                ".frameplayer-" + Reservation.ToString("N") + ".mp4");

            if (string.Equals(_destination, TemporaryPath, StringComparison.OrdinalIgnoreCase))
            {
                throw new IOException("The export destination cannot be its staging file.");
            }

            _ownsFile = !options.Reservation.HasValue;
            if (_ownsFile)
            {
                var existing = new FileInfo(_destination);
                if (existing.Exists)
                {
                    if (!options.OverwriteExisting)
                    {
                        throw new IOException("The export destination already exists. Choose a new name or confirm replacement.");
                    }
                    _approvedFile = (existing.Length, existing.LastWriteTimeUtc);
                }
                using var reservation = new FileStream(TemporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            }
            else
            {
                var file = new FileInfo(TemporaryPath);
                if (!file.Exists || file.LinkTarget != null || file.Length != 0)
                {
                    throw new IOException("The export staging file is not an empty reserved file.");
                }
            }
        }

        internal Guid Reservation { get; }

        internal string TemporaryPath { get; }

        internal void EnsureNotInput(string path)
        {
            var input = Path.GetFullPath(path);
            if (string.Equals(input, _destination, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(input, TemporaryPath, StringComparison.OrdinalIgnoreCase) ||
                (File.Exists(_destination) && File.Exists(input) && string.Equals(
                    ResolveLinkedPath(new FileInfo(input)), ResolveLinkedPath(new FileInfo(_destination)),
                    StringComparison.OrdinalIgnoreCase)))
            {
                throw new IOException("Export cannot overwrite an input file.");
            }
        }

        // Resolve directory links as well: a source opened through a linked folder
        // can otherwise name the very same directory entry as an approved destination.
        private static string ResolveLinkedPath(FileSystemInfo item)
        {
            var parent = item is DirectoryInfo directory ? directory.Parent : ((FileInfo)item).Directory;
            if (parent == null)
            {
                return item.FullName;
            }
            var target = item.ResolveLinkTarget(returnFinalTarget: true);
            return target == null ? Path.Combine(ResolveLinkedPath(parent), item.Name) : ResolveLinkedPath(target);
        }

        internal void CommitIfOwner(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_ownsFile)
            {
                var staged = new FileInfo(TemporaryPath);
                if (!staged.Exists || staged.LinkTarget != null || staged.Length == 0)
                {
                    throw new IOException("The export host did not write a completed staging file.");
                }

                if (_approvedFile is { } approved)
                {
                    var current = new FileInfo(_destination);
                    if (!current.Exists || (current.Length, current.LastWriteTimeUtc) != approved)
                    {
                        throw new IOException("The export destination changed during encoding. Choose the output again.");
                    }
                }
                File.Move(TemporaryPath, _destination, overwrite: _approvedFile.HasValue);
                _committed = true;
            }
        }

        public void Dispose()
        {
            if (_ownsFile && !_committed)
            {
                try
                {
                    File.Delete(TemporaryPath);
                }
                catch (IOException)
                {
                    // Cleanup must not hide an encoding or promotion failure.
                }
                catch (UnauthorizedAccessException)
                {
                    // The directory may no longer be writable.
                }
            }
        }
    }
}
