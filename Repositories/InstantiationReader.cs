using Interpreter.Services;
using Parser.Models;
using Parser.Repositories;
using static Parser.Models.Constants.TYPE;

namespace Interpreter.Repositories;

/// <summary>
/// Reads a component instantiation (<c>label : [component] c | entity lib.e[(arch)] | configuration cfg
/// [generic map (…)] [port map (…)] ;</c>) from the stream, the label already consumed: the
/// architecture's and a generate body's instances (v3.2.7 L5).
/// </summary>
internal static class InstantiationReader
{
    /// <summary>
    /// The instance at the stream's position, which ends after its <c>;</c>. In a generate body,
    /// <paramref name="parameters"/> holds the value of each generate parameter in scope; each appears
    /// in the actuals of the maps by its value, as GHDL's elaboration gives one copy per iteration.
    /// </summary>
    public static ComponentInstance Read(TokenStream stream, string label, IReadOnlyDictionary<string, string>? parameters = null)
    {
        var instance = new ComponentInstance { InstanceName = label, SourceLine = stream.Current?.SourceLine ?? 0 };

        // `component c` names the component as a bare `c` does (G24).
        if (Is(stream, "component")) stream.MoveNext();

        // `configuration [lib.]cfg`: the configuration names the unit instantiated (G20).
        if (Is(stream, "configuration"))
        {
            stream.MoveNext();
            instance.EntityName = (stream.Current?.Value ?? string.Empty).Split('.')[^1];
            stream.MoveNext();
        }
        else if (Is(stream, "entity"))
        {
            // `entity [lib.]e[(arch)]`
            stream.MoveNext();
            string entityRef = stream.Current?.Value ?? string.Empty;
            stream.MoveNext();
            if (stream.Current?.Value == ".")
            {
                instance.LibraryName = entityRef;
                stream.MoveNext();
                instance.EntityName = stream.Current?.Value ?? string.Empty;
                stream.MoveNext();
            }
            else instance.EntityName = entityRef;

            if (stream.Current?.Value == "(")
            {
                stream.MoveNext();
                instance.ArchitectureName = stream.Current?.Value;
                while (stream.Current != null && stream.Current.Value != ")") stream.MoveNext();
                if (stream.Current?.Value == ")") stream.MoveNext();
            }
        }
        else
        {
            // A component name (with its declaration).
            instance.EntityName = stream.Current?.Value ?? string.Empty;
            stream.MoveNext();
        }

        if (Is(stream, "generic"))
        {
            stream.MoveNext();
            if (Is(stream, "map")) { stream.MoveNext(); ReadAssociationList(stream, instance.GenericAssociations, parameters); }
        }
        if (Is(stream, "port"))
        {
            stream.MoveNext();
            if (Is(stream, "map")) { stream.MoveNext(); ReadAssociationList(stream, instance.PortAssociations, parameters); }
        }
        if (stream.Current?.Value == ";") stream.MoveNext();
        return instance;
    }

    private static bool Is(TokenStream stream, string word) => string.Equals(stream.Current?.Value, word, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The parenthesized association list at the stream's position (nested parentheses included), as
    /// written, into <paramref name="into"/>; the stream ends after its closing <c>)</c>. Nothing when the
    /// stream is not at <c>(</c>.
    /// </summary>
    private static void ReadAssociationList(TokenStream stream, List<string> into, IReadOnlyDictionary<string, string>? parameters)
    {
        if (stream.Current?.Value != "(") return;
        int open = stream.Position;
        stream.MoveNext();
        for (int depth = 1; stream.Current != null && depth > 0; stream.MoveNext())
            depth += stream.Current.Value switch { "(" => 1, ")" => -1, _ => 0 };
        var tokens = stream.Slice(open + 1, stream.Position - 1);
        foreach (var association in Associations(tokens))
        {
            string text = string.Join(" ", association.Select((t, i) => Actual(t, i, association, parameters)));
            if (text.Trim().Length > 0) into.Add(text.Trim());
        }
    }

    // The associations of a list: its tokens split at the top-level commas.
    private static IEnumerable<List<Token>> Associations(IReadOnlyList<Token> tokens)
    {
        var current = new List<Token>();
        int depth = 0;
        foreach (var t in tokens)
        {
            if (t.Value == "(") depth++;
            else if (t.Value == ")") depth--;
            else if (t.Value == "," && depth == 0) { yield return current; current = []; continue; }
            current.Add(t);
        }
        yield return current;
    }

    // A token of an association as written, or a generate parameter's value on the actual's side (after `=>`).
    private static string Actual(Token token, int index, List<Token> association, IReadOnlyDictionary<string, string>? parameters)
    {
        if (parameters is null || token.Type != IDENTIFIERS || !parameters.TryGetValue(token.Value, out var value)) return token.Value;
        int arrow = association.FindIndex(t => t.Value == "=>");
        return index > arrow ? value : token.Value;
    }
}
