namespace Interpreter.Synthesis;

/// <summary>
/// What a device's fabric offers the technology mapping (v3.2.6 L1): the inputs of its LUTs, whether
/// adders ride a dedicated carry chain, what its flip-flops absorb (clock enable, synchronous or
/// asynchronous reset/set — no LUT for those multiplexers), its block RAM and its multipliers. The
/// estimate reads these values and never asks which family it is (OCP: a new family is a new profile
/// in the device catalog, not a branch in the mapper).
/// </summary>
/// <param name="Family">The family the values describe (as the device catalog names it).</param>
/// <param name="LutInputs">Inputs of one LUT (4: iCE40, Cyclone IV, ECP5; 6: Spartan-6, Artix-7).</param>
/// <param name="CarryChain">Adders and subtractors take one LUT per bit on a dedicated carry chain.</param>
/// <param name="FfClockEnable">Flip-flops have a clock-enable input.</param>
/// <param name="FfReset">Flip-flops have a (synchronous or asynchronous) reset/set input.</param>
/// <param name="BramBits">Bits of one block RAM (0: none).</param>
/// <param name="MinBramBits">The smallest memory placed in block RAM (smaller ones are logic).</param>
/// <param name="BramSyncReadOnly">Block RAM reads are registered: a memory read without a register stays in logic.</param>
/// <param name="DspWidth">Operand width of one hard multiplier (0: none — multipliers become LUTs).</param>
public sealed record FabricProfile(
    string Family,
    int LutInputs,
    bool CarryChain,
    bool FfClockEnable,
    bool FfReset,
    int BramBits,
    int MinBramBits,
    bool BramSyncReadOnly,
    int DspWidth)
{
    /// <summary>
    /// Lattice iCE40 HX (iCE40 HX1K–8K data sheet, FPGA-DS-02029): SB_LUT4 + SB_CARRY, SB_DFF{E}{S|R|SS|SR},
    /// 4 Kbit SB_RAM40_4K with registered reads, no DSP. What <c>yosys synth_ice40</c> maps to: the
    /// profile <c>SimulatorBench lutcheck</c> compares with.
    /// </summary>
    public static FabricProfile Ice40Hx { get; } = new("iCE40 HX", 4, true, true, true, 4096, 1024, true, 0);

    /// <summary>
    /// The profile when the device is not known: a generic fabric of 4-input LUTs with carry chain, flip-flops with
    /// clock enable and reset, 18 Kbit block RAM (memories of 1024 bits or more) and 18×18 multipliers — the
    /// assumptions the estimate made before device profiles existed, so a design without a device keeps its
    /// block RAM and DSP counts.
    /// </summary>
    public static FabricProfile Default { get; } = new("generic", 4, true, true, true, 18 * 1024, 1024, true, 18);
}
