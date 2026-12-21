namespace Interpreter.Ir;

/// <summary>
/// The canonical states of one logic element in the IR (v3.3.1 C): the nine values <c>U X 0 1 Z W L H -</c>, numbered
/// in this order (the numbering <see cref="IrValue"/> and <see cref="Interpreter.Engine.Models.LogicVector"/> pack, so
/// equality and hashes are the same in every language). A language uses the subset it needs (a 4-state language: 0, 1,
/// X, Z) and declares how they resolve and what an edge is with its <see cref="IrLogicSystem"/>; what a state <i>is</i>
/// (<c>L</c> a weak 0, <c>H</c> a weak 1, the rest no level) is fixed here.
/// </summary>
public static class IrLogic
{
    /// <summary>The states in their canonical order (index = packed value).</summary>
    public const string States = "UX01ZWLH-";

    /// <summary>The index of state <paramref name="c"/> (upper case), or -1 when it is not one.</summary>
    public static int IndexOf(char c) => States.IndexOf(c);

    /// <summary>Upper-case form of <paramref name="c"/> (<c>x</c> → <c>X</c>): the IR spells states in upper case.</summary>
    public static char Norm(char c) => c is >= 'a' and <= 'z' ? (char)(c - 32) : c;

    /// <summary>True when <paramref name="c"/> is one of the states (any case).</summary>
    public static bool IsState(char c) => IndexOf(Norm(c)) >= 0;

    /// <summary>True when every character of <paramref name="s"/> is a state and there is at least one.</summary>
    public static bool IsVector(string s)
    {
        foreach (char c in s) if (!IsState(c)) return false;
        return s.Length > 0;
    }

    /// <summary>The level a state stands for, strength stripped: <c>0/L</c> → <c>0</c>, <c>1/H</c> → <c>1</c>, anything else → <c>X</c>.</summary>
    public static char Level(char c) => Norm(c) switch
    {
        '0' or 'L' => '0',
        '1' or 'H' => '1',
        _ => 'X',
    };
}
