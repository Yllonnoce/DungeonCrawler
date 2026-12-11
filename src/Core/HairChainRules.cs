using System.Text.RegularExpressions;

namespace DungeonCrawler.Core;

/// <summary>
/// One chain of hair bones on a character from the 3dObject viewer, root first, with how it moves. Lengths are in the
/// model file's own units; stiffness, drag and gravity are the viewer's Hair panel values.
/// </summary>
public sealed record ChainSpec(string[] Bones, float Stiffness = 1f, float Drag = 0.4f, float Gravity = 0.2f, float SegmentLength = 0f, float Radius = 0.01f);

/// <summary>
/// A shape the hair stays out of, on one bone: a sphere at <see cref="Offset"/> from the bone, or a capsule running
/// from there along <see cref="TailOffset"/>. Offsets are in the model file's units and axes.
/// </summary>
public sealed record ColliderSpec(string Bone, string Kind, float Radius, float[] Offset, float[] TailOffset);

/// <summary>The engine-free part of hair chains: which bones make a chain, and which settings are safe to use.</summary>
public static partial class HairChainRules
{
    [GeneratedRegex(@"^Hair(\d+)_(\d+)$")] private static partial Regex ChainBone();

    /// <summary>
    /// The chains a skeleton has, read off its bone names alone (Hair&lt;chain&gt;_&lt;bone&gt;, both counted from 1), with
    /// default settings. A chain is the unbroken run of bones from 1: a bone past a gap has nothing to hang from.
    /// </summary>
    public static List<ChainSpec> FromBoneNames(IEnumerable<string> names)
    {
        var byChain = new SortedDictionary<int, SortedSet<int>>();
        foreach (var n in names)
        {
            var m = ChainBone().Match(n);
            if (!m.Success || !int.TryParse(m.Groups[1].Value, out var k) || !int.TryParse(m.Groups[2].Value, out var i)) continue;
            if (!byChain.TryGetValue(k, out var set)) byChain[k] = set = new SortedSet<int>();
            set.Add(i);
        }
        var chains = new List<ChainSpec>();
        foreach (var (k, set) in byChain)
        {
            var bones = new List<string>();
            for (var i = 1; set.Contains(i); i++) bones.Add($"Hair{k}_{i}");
            if (bones.Count > 0) chains.Add(new ChainSpec(bones.ToArray()));
        }
        return chains;
    }

    /// <summary>A hair piece's mesh (HairMesh&lt;piece&gt;_&lt;part&gt;): left out when a character's height is measured.</summary>
    public static bool IsHairMesh(string nodeName) => nodeName.StartsWith("HairMesh", StringComparison.Ordinal);

    /// <summary>The same chain with every setting inside the range the viewer allows; an unreadable one takes the default.</summary>
    public static ChainSpec Sane(ChainSpec c) => c with
    {
        Stiffness = Clamp(c.Stiffness, 0f, 5f, 1f),
        Drag = Clamp(c.Drag, 0f, 1f, 0.4f),
        Gravity = Clamp(c.Gravity, 0f, 5f, 0.2f),
        SegmentLength = float.IsFinite(c.SegmentLength) && c.SegmentLength > 0f ? c.SegmentLength : 0.05f,
        Radius = float.IsFinite(c.Radius) && c.Radius > 0f ? c.Radius : 0.01f,
    };

    private static float Clamp(float v, float lo, float hi, float fallback) => float.IsFinite(v) ? Math.Clamp(v, lo, hi) : fallback;
}
