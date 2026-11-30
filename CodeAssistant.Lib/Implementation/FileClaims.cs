namespace CodeAssistant.Lib.Implementation
{
    internal sealed class FileClaims
    {
        private readonly object _lock = new();
        private readonly Dictionary<string, string> _owners = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        private readonly Dictionary<string, HashSet<string>> _files = new(StringComparer.Ordinal);

        public string? TryClaim(string taskId, string relativePath)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(taskId);
            ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);
            string path = Normalize(relativePath);
            lock (_lock)
            {
                if (_owners.TryGetValue(path, out string? owner))
                {
                    return owner == taskId ? null : owner;
                }

                _owners.Add(path, taskId);
                if (!_files.TryGetValue(taskId, out HashSet<string>? files))
                {
                    files = new HashSet<string>(_owners.Comparer);
                    _files.Add(taskId, files);
                }
                files.Add(path);
                return null;
            }
        }

        public IReadOnlyCollection<string> GetFiles(string taskId)
        {
            lock (_lock)
            {
                return _files.TryGetValue(taskId, out HashSet<string>? files) ? files.ToArray() : Array.Empty<string>();
            }
        }

        public void Release(string taskId)
        {
            lock (_lock)
            {
                if (_files.Remove(taskId, out HashSet<string>? files))
                {
                    foreach (string file in files) _owners.Remove(file);
                }
            }
        }

        private static string Normalize(string path)
        {
            List<string> parts = [];
            foreach (string part in path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                if (part == ".") continue;
                if (part == ".." && parts.Count > 0 && parts[^1] != "..") parts.RemoveAt(parts.Count - 1);
                else parts.Add(part);
            }
            return string.Join('/', parts);
        }
    }
}