using PhotoWeaving.Core.Collections;

namespace PhotoWeaving.Render.Shader;

/// <summary>
/// Shader specialisation for one tile (lossless): only the sets whose strips or shadows reach the
/// tile, only the sources those sets cycle, the shadow code only with the shadow on, the override resolution only when
/// the project has overrides. A set left out has zero coverage and zero shadow in the tile and the remaining code runs
/// the same operations, so a variant renders the same bytes as the full shader.
/// </summary>
/// <param name="Sets">Set positions in the project (ascending: the tie-break order).</param>
/// <param name="Sources">Source slots (project source positions) bound as children, ascending.</param>
/// <param name="BezierLayers">
/// Slots read from the two layer atlases of single Bézier strips (0 = no Bézier code): the most layers on one pixel of
/// the block. A pixel with an empty slot 0 runs the set code; otherwise the mixed stack (sets and Bézier layers).
/// </param>
/// <param name="OverrideCycles">
/// The overrides may form a directed cycle in a stack: the override resolution processes them newest first and drops
/// those that would close a cycle. Without (<see cref="ShaderScene.HasOverrideCycles"/> false) every override of a stack
/// is kept and the stack order follows from the override edges alone, which is the same result at a fraction of the size.
/// </param>
/// <param name="ReceiverNeighbours">
/// Bit p (set position): set p evaluates the strips ±1 of its nearest strip as layer contributions. A cleared bit is
/// exact only where their coverage is always zero (<see cref="ShaderScene.ReceiverNeighbours"/>).
/// </param>
/// <param name="CasterNeighbours">Bit p: set p casts shadows from the strips ±1 of its nearest strip at q (same rule).</param>
/// <param name="Casters">
/// Bit p: set p casts a shadow. Cleared only where the shadow is zero or lies under the caster's own opaque strip
/// (<see cref="ShaderScene.Reduce"/>).
/// </param>
/// <param name="OpaqueSources">Bit j (source slot): every sample of source j in the drawn region has alpha 1.</param>
/// <param name="CycleSites">
/// With <see cref="OverrideCycles"/>, bit k: stack k of the shader (<see cref="MainSite"/>, <see cref="CasterSite"/>,
/// <see cref="LitSite"/>) can hold an override cycle and runs the cycle resolution; a cleared bit is exact only where the
/// strips that stack can show carry no cycle of overrides (<see cref="ShaderScene.Reduce"/>).
/// </param>
/// <param name="Beziers">List indices of the single Bézier strips in the block's slots, ascending (with <see cref="BezierLayers"/>).</param>
/// <param name="BezierShadow">The mixed stack evaluates shadows (the project's shadow is on).</param>
public sealed record ShaderVariant(ValueList<int> Sets, ValueList<int> Sources, bool Shadow, bool Overrides, int BezierLayers = 0,
    bool OverrideCycles = false, int ReceiverNeighbours = -1, int CasterNeighbours = -1, int Casters = -1, int OpaqueSources = 0,
    UInt128 CycleSites = default, ValueList<int>? Beziers = null, bool BezierShadow = false)
{
    /// <summary>Every stack resolves cycles (the default of a variant with <see cref="OverrideCycles"/>).</summary>
    public static readonly UInt128 AllSites = UInt128.MaxValue;

    /// <summary>Stack of the primaries of all sets (variant slots).</summary>
    public const int MainSite = 0;

    /// <summary>Stack of caster slot <paramref name="c"/>'s strip h + <paramref name="s"/> − 1 at q and the other primaries.</summary>
    public static int CasterSite(int c, int s) => 1 + 3 * c + s;

    /// <summary>
    /// Stack of receiver slot <paramref name="r"/>'s neighbour strip n + <paramref name="t"/> − 1 (t = 0 or 2), caster
    /// slot <paramref name="c"/>'s strip h + <paramref name="s"/> − 1 and the other primaries.
    /// </summary>
    public static int LitSite(int r, int t, int c, int s) => 13 + ((2 * r + t / 2) * 4 + c) * 3 + s;

    /// <summary>Whether stack <paramref name="site"/> runs the cycle resolution.</summary>
    public bool CyclesAt(int site) => OverrideCycles && ((CycleSites == default ? AllSites : CycleSites) >> site & UInt128.One) != UInt128.Zero;

    public override string ToString() =>
        $"sets {Sets}, sources {Sources}{(Shadow ? ", shadow" : "")}{(Overrides ? OverrideCycles ? ", override cycles" : ", overrides" : "")}" +
        $"{(ReceiverNeighbours != -1 ? $", neighbours {ReceiverNeighbours:x}" : "")}{(CasterNeighbours != -1 ? $", caster neighbours {CasterNeighbours:x}" : "")}" +
        $"{(Shadow && Casters != -1 ? $", casters {Casters:x}" : "")}{(OpaqueSources != 0 ? $", opaque {OpaqueSources:x}" : "")}" +
        $"{(OverrideCycles && CycleSites != default && CycleSites != AllSites ? $", cycle sites {UInt128.PopCount(CycleSites)}" : "")}" +
        $"{(BezierLayers > 0 ? $", bezier slots {BezierLayers} strips {Beziers}{(BezierShadow ? " shadow" : "")}" : "")}";
}
