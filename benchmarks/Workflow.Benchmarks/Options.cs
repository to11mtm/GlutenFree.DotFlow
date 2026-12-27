namespace Workflow.Benchmarks;

using System.Globalization;

/// <summary>The command line: a scenario, then <c>--name value</c> pairs.</summary>
internal sealed class Options
{
    private readonly Dictionary<string, string> values = new(StringComparer.OrdinalIgnoreCase);

    public Options(IEnumerable<string> args)
    {
        string? name = null;
        foreach (var arg in args)
        {
            if (arg.StartsWith("--", StringComparison.Ordinal))
            {
                if (name is not null)
                {
                    this.values[name] = "true";
                }

                name = arg[2..];
            }
            else if (name is not null)
            {
                this.values[name] = arg;
                name = null;
            }
            else
            {
                this.Arguments.Add(arg);
            }
        }

        if (name is not null)
        {
            this.values[name] = "true";
        }
    }

    public List<string> Arguments { get; } = new();

    /// <summary>A short run that only shows that the harness works. Its numbers mean nothing.</summary>
    public bool Smoke => this.Flag("smoke");

    public string Text(string name, string standard) => this.values.TryGetValue(name, out var value) ? value : standard;

    public bool Flag(string name) => this.values.TryGetValue(name, out var value) && !value.Equals("false", StringComparison.OrdinalIgnoreCase);

    public int Number(string name, int standard, int smoke)
        => this.values.TryGetValue(name, out var value) ? int.Parse(value, CultureInfo.InvariantCulture) : this.Smoke ? smoke : standard;

    public string[] List(string name, string standard) => this.Text(name, standard).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    public int[] Numbers(string name, string standard, string smoke)
        => this.List(name, this.Smoke ? smoke : standard).Select(v => int.Parse(v, CultureInfo.InvariantCulture)).ToArray();
}
