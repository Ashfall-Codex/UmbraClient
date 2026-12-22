namespace UmbraSync.Services.CharaData;

public static class AppearanceCharacterGuesser
{
    private const int MinimumPrefixLength = 4;

    private static readonly char[] Separators = [' ', '-', '_', '.', ',', ';', ':', '/', '(', ')', '[', ']', '+', '&'];

    private static readonly HashSet<string> IgnoredWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "mcdf", "ufc", "new", "old", "the", "my", "test", "copy", "version", "outfit", "final",
        "nouveau", "nouvel", "nouvelle", "ancien", "ancienne", "le", "la", "les", "un", "une", "mon", "ma", "mes", "de", "du", "des",
        "copie", "tenue", "apparence", "chiffré", "chiffrée", "crypté", "cryptée", "encrypted", "sauvegarde", "backup",
    };

    public static IReadOnlyDictionary<string, string> Guess(IEnumerable<string> names, IEnumerable<string> knownCharacters)
    {
        var wordsByName = names.Distinct(StringComparer.Ordinal).ToDictionary(name => name, Split, StringComparer.Ordinal);
        var known = knownCharacters
            .Where(character => !string.IsNullOrWhiteSpace(character))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(character => character.Length)
            .Select(character => (Name: character, Words: Split(character)))
            .Where(character => character.Words.Length > 0)
            .ToList();

        var heads = wordsByName.Values
            .Select(words => Array.Find(words, IsMeaningful))
            .OfType<string>()
            .GroupBy(word => word, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => (Count: group.Count(), Name: PickSpelling(group)), StringComparer.OrdinalIgnoreCase);

        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, words) in wordsByName)
        {
            var match = known.Find(character => Matches(words, character.Words));
            if (match.Name != null)
            {
                result[name] = match.Name;
                continue;
            }

            var word = words.Where(w => IsMeaningful(w) && heads.ContainsKey(w)).MaxBy(w => heads[w].Count);
            result[name] = word == null ? string.Empty : heads[word].Name;
        }
        return result;
    }

    private static string[] Split(string name)
        => name.Split(Separators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static bool Matches(string[] words, string[] character)
    {
        for (int start = 0; start + character.Length <= words.Length; start++)
        {
            if (words.AsSpan(start, character.Length).SequenceEqual(character, StringComparer.OrdinalIgnoreCase)) return true;
        }

        return character.Length == 1 && character[0].Length >= MinimumPrefixLength
            && Array.Find(words, IsMeaningful) is { } head && head.StartsWith(character[0], StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsMeaningful(string word)
    {
        if (word.Length < 2 || IgnoredWords.Contains(word)) return false;
        var digits = word[0] is 'v' or 'V' ? word.AsSpan(1) : word.AsSpan();
        foreach (char c in digits)
        {
            if (!char.IsDigit(c)) return true;
        }
        return false;
    }

    private static string PickSpelling(IEnumerable<string> spellings)
    {
        var spelling = spellings
            .GroupBy(word => word, StringComparer.Ordinal)
            .OrderByDescending(group => char.IsUpper(group.Key[0]))
            .ThenByDescending(group => group.Count())
            .First().Key;
        return char.ToUpperInvariant(spelling[0]) + spelling[1..];
    }
}
