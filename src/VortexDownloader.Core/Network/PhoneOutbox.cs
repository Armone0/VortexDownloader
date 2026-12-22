using System.Security.Cryptography;

namespace VortexDownloader.Core.Network;

/// <summary>A PC file offered to the phone. <see cref="Id"/> is random; the path never leaves the PC.</summary>
public record PhoneOutboxItem(string Id, string Path, string Name, long Size);

/// <summary>The files the user chose to offer to the phone. In memory only; nothing is copied. Thread-safe.</summary>
public sealed class PhoneOutbox
{
    private readonly List<PhoneOutboxItem> _items = [];

    public IReadOnlyList<PhoneOutboxItem> Items { get { lock (_items) return _items.ToArray(); } }

    /// <summary>Null when the path is not a file or is already offered.</summary>
    public PhoneOutboxItem? Add(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists) return null;
        lock (_items)
        {
            if (_items.Any(i => string.Equals(i.Path, info.FullName, StringComparison.OrdinalIgnoreCase))) return null;
            var item = new PhoneOutboxItem(Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8)), info.FullName, info.Name, info.Length);
            _items.Add(item);
            return item;
        }
    }

    public void Remove(string id) { lock (_items) _items.RemoveAll(i => i.Id == id); }

    public void Clear() { lock (_items) _items.Clear(); }

    public PhoneOutboxItem? Find(string id) { lock (_items) return _items.Find(i => i.Id == id); }
}
