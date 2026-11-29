namespace LTEXP.Cli;

internal sealed class Arguments
{
    private readonly Dictionary<string, List<string>> options = new(StringComparer.Ordinal);
    public Arguments(IEnumerable<string> args, string[] allowed)
    {
        using var it = args.GetEnumerator();
        while (it.MoveNext())
        {
            string key = it.Current;
            if (!allowed.Contains(key)) throw new ArgumentException($"Unexpected option {key}");
            string value = "true";
            if (key != "--strict")
            {
                if (!it.MoveNext() || it.Current.StartsWith("--")) throw new ArgumentException($"Missing value for {key}");
                value = it.Current;
            }
            if (!options.TryGetValue(key, out var values)) options.Add(key, values = []);
            if (values.Count != 0 && key is not ("--volume-dir" or "--select")) throw new ArgumentException($"Repeated option {key}");
            values.Add(value);
        }
    }
    public string[] Many(string key) => options.TryGetValue(key, out var values) ? values.ToArray() : [];
    public string? Optional(string key) => Many(key).FirstOrDefault();
    public string Required(string key) => Optional(key) ?? throw new ArgumentException($"Missing option {key}");
}
