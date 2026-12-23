using System.Runtime.CompilerServices;
using Interpreter.Ir;
using Parser.Models;

namespace Interpreter.Vhdl.Models;

/// <summary>
/// Compatibility layer (v3.3.3 N1): <c>signal.Layout</c>, the VHDL record layout of an <see cref="IrSignal"/>, as a C# 14
/// extension property. The language-neutral core cannot name the parser's <see cref="RecordLayout"/>, so the property left
/// <see cref="IrSignal"/>; the IR describes a record's fields with <see cref="IrType.RecordLeaves"/> of
/// <see cref="IrSignal.DeclaredType"/>. <c>main</c>'s waveform model (<c>WaveformData.RowsOf</c>) still reads it; the UI branch
/// already reads the leaves (queue P19), so this goes once that branch reaches <c>main</c> (handoff «Pendientes»).
/// </summary>
public static class IrSignalRecordLayout
{
    // The layout of each signal the VHDL front-end described (VhdlTypes.SignalOf), kept as long as the signal lives (an
    // IrSignal is compared by reference and never copied).
    private static readonly ConditionalWeakTable<IrSignal, RecordLayout> Layouts = new();

    /// <summary>Records <paramref name="layout"/> as the record layout of <paramref name="signal"/> (nothing for a non-record).</summary>
    internal static IrSignal WithLayout(this IrSignal signal, RecordLayout? layout)
    {
        if (layout is not null) Layouts.AddOrUpdate(signal, layout);
        return signal;
    }

    extension(IrSignal signal)
    {
        /// <summary>The fields of a record (<see cref="IrTypeKind.Record"/>) as the VHDL front-end laid them out, or null.</summary>
        public RecordLayout? Layout => Layouts.TryGetValue(signal, out var layout) ? layout : null;
    }
}
