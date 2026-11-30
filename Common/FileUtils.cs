using System;
using System.Collections.Generic;
using System.Text;

namespace TM_GenericMapping.Common;

public static class FileUtils
{
    public static string? ResolveRealPath(string? path)
    {
        if(string.IsNullOrWhiteSpace(path))
            return path;
        var full = Path.GetFullPath(path);

        // The path itself may be the link (e.g. Documents\Trackmania without a trailing separator); the loop below only
        // checks its parents.
        FileSystemInfo self = Directory.Exists(full) ? new DirectoryInfo(full) : new FileInfo(full);
        if (self.Exists)
        {
            try
            {
                if (self.ResolveLinkTarget(returnFinalTarget: true) is { } selfTarget)
                    return selfTarget.FullName;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        var current = new DirectoryInfo(Path.GetDirectoryName(full)!);
        var tail = Path.GetFileName(full);

        while (current is not null)
        {
            // directories that don't exist yet (first export into a new folder) can't be links
            FileSystemInfo? target = null;
            if (current.Exists)
            {
                try { target = current.ResolveLinkTarget(returnFinalTarget: true); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            if (target is not null)
                return Path.Combine(target.FullName, tail);

            tail = Path.Combine(current.Name, tail);
            current = current.Parent;
        }
        return full;
    }
}
