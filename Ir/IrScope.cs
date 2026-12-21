namespace Interpreter.Ir;

/// <summary>
/// Where the objects of a design or of a subprogram body resolve when its statements are described (v3.2.4 D; opaque
/// since v3.3.1 G2): the front-end makes and reads it; the IR only binds it to its statements and expressions and hands it
/// back to the front-end's descriptions.
/// </summary>
internal abstract class IrScope;
