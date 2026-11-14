namespace BusinessOS.Application.Abstraction;

// Counts the model tokens spent by the AI calls made inside a `using var meter = AiTokenMeter.Begin()` block, so the
// usage screen shows real token numbers. The Gemini client reports each answer's usageMetadata.totalTokenCount via Add;
// it flows through async calls (AsyncLocal), so concurrent requests never mix their counts.
public static class AiTokenMeter
{
    private static readonly AsyncLocal<Scope?> Current = new();

    public static Scope Begin()
    {
        var scope = new Scope(Current.Value);
        Current.Value = scope;
        return scope;
    }

    public static void Add(int tokens)
    {
        for (var scope = Current.Value; scope is not null; scope = scope.Parent)
        {
            scope.Total += Math.Max(tokens, 0);
        }
    }

    public sealed class Scope(Scope? parent) : IDisposable
    {
        internal Scope? Parent { get; } = parent;

        public int Total { get; internal set; }

        public void Dispose() => Current.Value = Parent;
    }
}
