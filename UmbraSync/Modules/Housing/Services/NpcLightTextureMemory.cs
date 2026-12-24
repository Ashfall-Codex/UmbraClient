using Microsoft.Extensions.Logging;
using System.Text;
using UmbraSync.Utils;

namespace UmbraSync.Modules.Housing.Services;

public sealed class NpcLightTextureMemory
{
    public const string FileName = "npc_light_textures.txt";
    public const int MaxEntries = 8192;

    private const string RulesVersion = "1";
    private const string NormalMapTag = "n";
    private const string PlainTag = "t";
    private const char Separator = '|';

    private readonly ILogger<NpcLightTextureMemory> _logger;
    private readonly string _filePath;
    private readonly Lock _lock = new();
    private readonly Dictionary<Key, LinkedListNode<Item>> _items = [];
    private readonly LinkedList<Item> _order = [];
    private readonly Dictionary<string, int> _produced = new(StringComparer.OrdinalIgnoreCase);
    private bool _dirty;

    private readonly record struct Key(string Source, bool NormalMap);
    private readonly record struct Item(Key Key, string Light);

    public NpcLightTextureMemory(ILogger<NpcLightTextureMemory> logger, string directory)
    {
        _logger = logger;
        _filePath = Path.Combine(directory, FileName);
        Load();
    }

    public int Count
    {
        get { lock (_lock) return _items.Count; }
    }

    public bool IsLight(string hash)
    {
        lock (_lock) return _produced.ContainsKey(hash);
    }

    public bool TryGet(string source, bool normalMap, out string? light)
    {
        lock (_lock)
        {
            light = null;
            if (!_items.TryGetValue(KeyOf(source, normalMap), out var node)) return false;
            if (node != _order.Last)
            {
                _order.Remove(node);
                _order.AddLast(node);
                _dirty = true;
            }
            light = node.Value.Light.Length == 0 ? null : node.Value.Light;
            return true;
        }
    }

    public void Remember(string source, bool normalMap, string? light)
    {
        lock (_lock)
        {
            Put(KeyOf(source, normalMap), light?.ToUpperInvariant() ?? string.Empty);
            _dirty = true;
        }
    }

    public void Save()
    {
        lock (_lock)
        {
            if (!_dirty) return;

            string temp = $"{_filePath}.{Guid.NewGuid():N}.tmp";
            try
            {
                var text = new StringBuilder();
                foreach (var item in _order)
                {
                    text.Append(RulesVersion).Append(Separator)
                        .Append(item.Key.Source).Append(Separator)
                        .Append(item.Key.NormalMap ? NormalMapTag : PlainTag).Append(Separator)
                        .Append(item.Light).Append(Separator).Append('\n');
                }

                Directory.CreateDirectory(Path.GetDirectoryName(_filePath)!);
                File.WriteAllText(temp, text.ToString());
                File.Move(temp, _filePath, overwrite: true);
                _dirty = false;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Mémoire des textures allégées non enregistrée");
                TryDelete(temp);
            }
        }
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(_filePath)) return;

            int ignored = 0;
            foreach (string line in File.ReadLines(_filePath))
            {
                if (Parse(line) is { } item) Put(item.Key, item.Light);
                else ignored++;
            }
            if (ignored > 0) _logger.LogDebug("Mémoire des textures allégées : {Count} lignes ignorées", ignored);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Mémoire des textures allégées illisible");
        }
    }

    private static Item? Parse(string line)
    {
        string[] parts = line.Split(Separator);
        if (parts.Length != 5 || parts[4].Length != 0 || !string.Equals(parts[0], RulesVersion, StringComparison.Ordinal)) return null;
        if (!FileHash.IsAccepted(parts[1]) || (parts[3].Length > 0 && !FileHash.IsAccepted(parts[3]))) return null;
        if (parts[2] is not (NormalMapTag or PlainTag)) return null;
        return new Item(KeyOf(parts[1], string.Equals(parts[2], NormalMapTag, StringComparison.Ordinal)), parts[3].ToUpperInvariant());
    }

    private static Key KeyOf(string source, bool normalMap) => new(source.ToUpperInvariant(), normalMap);

    private void Put(Key key, string light)
    {
        if (_items.TryGetValue(key, out var known)) Forget(known);
        _items[key] = _order.AddLast(new Item(key, light));
        if (light.Length > 0) _produced[light] = _produced.GetValueOrDefault(light) + 1;
        while (_items.Count > MaxEntries) Forget(_order.First!);
    }

    private void Forget(LinkedListNode<Item> node)
    {
        _order.Remove(node);
        _items.Remove(node.Value.Key);
        string light = node.Value.Light;
        if (light.Length == 0) return;
        if (_produced[light] == 1) _produced.Remove(light);
        else _produced[light]--;
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;
        }
    }
}
