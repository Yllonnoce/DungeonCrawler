using Godot;

namespace DungeonCrawler.Core;

/// <summary>
/// Makes the hair of a character from the 3dObject viewer move: the chains of Hair bones its export carries are handed
/// to Godot's spring-bone simulator, with the shapes on the body the hair stays out of. A model without chains is left alone.
/// </summary>
public static class HairChains
{
    /// <summary>
    /// The chains and body shapes of a model: from the rig description the viewer writes into the file (kept by the
    /// importer as "extras" metadata) when it is there, else from the bone names with default settings and no shapes.
    /// </summary>
    public static (List<ChainSpec> Chains, List<ColliderSpec> Colliders, string Source) Read(Node root, Skeleton3D skeleton)
    {
        if (FindRig(root) is { } rig && rig.TryGetValue("chains", out var chainsVar) && chainsVar.VariantType == Variant.Type.Array)
        {
            var chains = new List<ChainSpec>();
            foreach (var cv in chainsVar.AsGodotArray())
            {
                if (cv.VariantType != Variant.Type.Dictionary) continue;
                var c = cv.AsGodotDictionary();
                if (!c.TryGetValue("bones", out var bv) || bv.VariantType != Variant.Type.Array) continue;
                var bones = bv.AsGodotArray().Select(b => b.AsString()).ToArray();
                chains.Add(new ChainSpec(bones, Num(c, "stiffness", 1f), Num(c, "drag", 0.4f), Num(c, "gravity", 0.2f), Num(c, "segmentLength", 0f), Num(c, "radius", 0.01f)));
            }
            var colliders = new List<ColliderSpec>();
            if (rig.TryGetValue("colliders", out var colVar) && colVar.VariantType == Variant.Type.Array)
                foreach (var cv in colVar.AsGodotArray())
                {
                    if (cv.VariantType != Variant.Type.Dictionary) continue;
                    var c = cv.AsGodotDictionary();
                    var bone = c.TryGetValue("bone", out var b) ? b.AsString() : "";
                    var radius = Num(c, "radius", 0f);
                    if (bone == "" || !(radius > 0f)) continue;
                    colliders.Add(new ColliderSpec(bone, c.TryGetValue("kind", out var k) ? k.AsString() : "sphere", radius, Vec(c, "offset"), Vec(c, "tailOffset")));
                }
            if (chains.Count > 0) return (chains, colliders, "rig description");
        }
        var names = Enumerable.Range(0, skeleton.GetBoneCount()).Select(i => skeleton.GetBoneName(i));
        return (HairChainRules.FromBoneNames(names), new List<ColliderSpec>(), "bone names");
    }

    /// <summary>
    /// Sets the simulator up under the model's skeleton and returns it, or null when the model has no hair chains.
    /// <paramref name="unit"/> is how many metres one of the model's units is in the world (the scale the model was
    /// given): the viewer's stiffness and gravity are per model unit, the simulator's per metre.
    /// </summary>
    public static SpringBoneSimulator3D? Attach(Node root, float unit = 1f)
    {
        if (FindSkeleton(root) is not { } skeleton) return null;
        var (found, colliders, source) = Read(root, skeleton);
        var chains = found.Where(c => c.Bones.Length > 0 && c.Bones.All(b => skeleton.FindBone(b) >= 0)).Select(HairChainRules.Sane).ToList();
        if (chains.Count == 0) return null;
        if (!float.IsFinite(unit) || unit <= 0f) unit = 1f;

        var sim = new SpringBoneSimulator3D { Name = "HairSpring" };
        skeleton.AddChild(sim);
        sim.SettingCount = chains.Count;
        for (var i = 0; i < chains.Count; i++)
        {
            var c = chains[i];
            sim.SetRootBoneName(i, c.Bones[0]);
            sim.SetEndBoneName(i, c.Bones[^1]);
            // the last bone has no child to point at: it is given a tail one segment long, along the chain
            sim.SetExtendEndBone(i, true);
            sim.SetEndBoneDirection(i, c.Bones.Length > 1 ? SkeletonModifier3D.BoneDirection.FromParent : SkeletonModifier3D.BoneDirection.MinusY);
            sim.SetEndBoneLength(i, c.SegmentLength);
            sim.SetCenterFrom(i, SpringBoneSimulator3D.CenterFrom.WorldOrigin);
            sim.SetIndividualConfig(i, false);
            sim.SetStiffness(i, c.Stiffness * unit);
            sim.SetDrag(i, c.Drag);
            sim.SetGravity(i, c.Gravity * unit);
            sim.SetGravityDirection(i, Vector3.Down);
            sim.SetRadius(i, c.Radius);
            sim.SetEnableAllChildCollisions(i, true);
        }
        var shapes = 0;
        foreach (var c in colliders)
        {
            if (skeleton.FindBone(c.Bone) < 0) continue;
            var offset = new Vector3(c.Offset[0], c.Offset[1], c.Offset[2]);
            var tail = new Vector3(c.TailOffset[0], c.TailOffset[1], c.TailOffset[2]);
            SpringBoneCollision3D shape;
            if (c.Kind == "capsule" && tail.Length() > 1e-5f)
            {
                // a capsule lies along its own Y: turned onto the tail, centred halfway along it
                shape = new SpringBoneCollisionCapsule3D { Radius = c.Radius, Height = tail.Length() + 2f * c.Radius };
                sim.AddChild(shape);
                shape.BoneName = c.Bone;
                shape.PositionOffset = offset + tail * 0.5f;
                var dir = tail.Normalized();
                shape.RotationOffset = dir.Dot(Vector3.Up) < -0.9999f ? new Quaternion(Vector3.Right, Mathf.Pi) : new Quaternion(Vector3.Up, dir);
            }
            else
            {
                shape = new SpringBoneCollisionSphere3D { Radius = c.Radius };
                sim.AddChild(shape);
                shape.BoneName = c.Bone;
                shape.PositionOffset = offset;
            }
            shape.Name = $"HairShape{++shapes}";
        }
        GD.Print($"[HairChains] {chains.Count} chain(s) of {string.Join("+", chains.Select(c => c.Bones.Length))} bones, {shapes} shape(s), from the {source}");
        return sim;
    }

    private static Godot.Collections.Dictionary? FindRig(Node n)
    {
        if (n.HasMeta("extras") && n.GetMeta("extras") is { VariantType: Variant.Type.Dictionary } extras
            && extras.AsGodotDictionary().TryGetValue("viewerRig", out var rig) && rig.VariantType == Variant.Type.Dictionary) return rig.AsGodotDictionary();
        foreach (var child in n.GetChildren()) if (FindRig(child) is { } found) return found;
        return null;
    }

    private static Skeleton3D? FindSkeleton(Node n)
    {
        if (n is Skeleton3D s) return s;
        foreach (var child in n.GetChildren()) if (FindSkeleton(child) is { } found) return found;
        return null;
    }

    private static float Num(Godot.Collections.Dictionary d, string key, float fallback) =>
        d.TryGetValue(key, out var v) && v.VariantType is Variant.Type.Float or Variant.Type.Int ? v.AsSingle() : fallback;

    private static float[] Vec(Godot.Collections.Dictionary d, string key)
    {
        var o = new float[3];
        if (!d.TryGetValue(key, out var v) || v.VariantType != Variant.Type.Array) return o;
        var a = v.AsGodotArray();
        for (var i = 0; i < 3 && i < a.Count; i++) if (a[i].VariantType is Variant.Type.Float or Variant.Type.Int) o[i] = a[i].AsSingle();
        return o;
    }
}
