using System.Collections.Frozen;
using System.Text.Json;

namespace LeCrocodile.Reviews.Api;

public sealed class CocktailPhotoCatalog
{
    private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions { AllowDuplicateProperties = false };
    private readonly FrozenDictionary<string, string> names;
    private readonly FrozenDictionary<string, string> filePaths;
    private readonly string directory;

    public CocktailPhotoCatalog(string assetsDirectory, CocktailCatalog cocktails)
    {
        directory = Path.Combine(assetsDirectory, "Images", "Cocktails");
        using FileStream stream = File.OpenRead(Path.Combine(assetsDirectory, "assets.json"));
        Dictionary<string, string> entries = JsonSerializer.Deserialize<Dictionary<string, string>>(stream, JsonOptions)
            ?? throw new InvalidDataException("The photo catalog cannot be null.");
        foreach ((string id, string name) in entries)
        {
            if (!cocktails.Contains(id) || string.IsNullOrWhiteSpace(name) || name.StartsWith('.')
                || name.IndexOfAny(['/', '\\', ':']) >= 0 || name.Any(char.IsControl)
                || Path.GetExtension(name).ToLowerInvariant() is not (".jpg" or ".jpeg" or ".jxl"))
            {
                throw new InvalidDataException($"Invalid cocktail ID or photo filename for '{id}' in assets.json.");
            }
        }

        names = entries.ToFrozenDictionary(StringComparer.Ordinal);
        // Preserve actual filename casing on Linux, including .JXL exports.
        filePaths = Directory.EnumerateFiles(directory)
            .ToFrozenDictionary(path => Path.GetFileName(path), StringComparer.OrdinalIgnoreCase);
    }

    public FileStream? Open(string cocktailId, bool jpegOnly)
    {
        if (!names.TryGetValue(cocktailId, out string? name))
        {
            return null;
        }

        if (!jpegOnly && TryOpen(Path.ChangeExtension(name, ".jxl")) is FileStream jpegXl)
        {
            return jpegXl;
        }

        bool preferLongExtension = name.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase);
        return TryOpen(Path.ChangeExtension(name, preferLongExtension ? ".jpeg" : ".jpg"))
            ?? TryOpen(Path.ChangeExtension(name, preferLongExtension ? ".jpg" : ".jpeg"));
    }

    private FileStream? TryOpen(string name)
    {
        string path = filePaths.GetValueOrDefault(name) ?? Path.Combine(directory, name);
        try
        {
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
                65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }
}
