using Umpk;
using Umpk.Geometry;
using Umpk.Game.Registries;
using Umpk.Game.World;

namespace DMCBK.Core;

/// <summary>Chooses where to look to put a block under the crosshair. The centre of the cell is empty space for a button, a ladder or a carpet, so the block's own outline decides.</summary>
internal static class BlockAim
{
    // Face points sit just inside the box, so rounding the view angles cannot slide the ray past its edge.
    private const double FaceInset = 0.01;

    /// <summary>Returns the first point of the block's outline that is visible from <paramref name="eye"/>, or the best hidden one when nothing is. A block without outline data uses its centre.</summary>
    public static Vec3d Resolve(World world, IBlockShapeSource shapes, Vec3d eye, BlockPos block, double maxDistance)
    {
        Identifier heldItem = Identifier.Minecraft("air");
        Vec3d? hidden = null;
        foreach (Vec3d point in Candidates(Outline(world, shapes, block, heldItem), block))
        {
            Vec3d ray = point - eye;
            double length = Math.Sqrt(ray.LengthSqr());
            if (length < 1e-6)
                return point;
            hidden ??= point;
            BlockHitResult hit = Raycast.CastBlockWithContext(world, eye, eye.Add(ray.Scale(maxDistance / length)), includeFluids: false, shapes, heldItem);
            if (hit.Hit && hit.BlockPos == block)
                return point;
        }
        return hidden ?? block.Center;
    }

    private static List<Aabb> Outline(World world, IBlockShapeSource shapes, BlockPos block, Identifier heldItem)
    {
        var boxes = new List<Aabb>();
        var origin = new Vec3d(block.X, block.Y, block.Z);
        if (shapes is IBlockTargetingSource targeting && targeting.TryGetTargetingShape(world, block, heldItem, out BlockTargetingShape shape))
        {
            foreach (Aabb box in shape.Outline.Span)
                boxes.Add(Move(box, origin.Add(shape.OutlineOffset)));
        }
        else
        {
            foreach (Aabb box in shapes.GetOutlineShapes(world.GetBlock(block)))
                boxes.Add(Move(box, origin));
        }
        boxes.Sort((left, right) => Volume(right).CompareTo(Volume(left)));
        return boxes;
    }

    private static IEnumerable<Vec3d> Candidates(List<Aabb> boxes, BlockPos block)
    {
        Vec3d center = block.Center;
        if (boxes.Exists(box => Contains(box, center)))
            yield return center;
        foreach (Aabb box in boxes)
            yield return box.GetCenter();
        foreach (Aabb box in boxes)
        {
            Vec3d middle = box.GetCenter();
            yield return new Vec3d(middle.X, Near(box.MaxY, middle.Y), middle.Z);
            yield return new Vec3d(Near(box.MinX, middle.X), middle.Y, middle.Z);
            yield return new Vec3d(Near(box.MaxX, middle.X), middle.Y, middle.Z);
            yield return new Vec3d(middle.X, middle.Y, Near(box.MinZ, middle.Z));
            yield return new Vec3d(middle.X, middle.Y, Near(box.MaxZ, middle.Z));
            yield return new Vec3d(middle.X, Near(box.MinY, middle.Y), middle.Z);
        }
    }

    private static double Near(double face, double middle) => face + (middle - face) * FaceInset;

    private static Aabb Move(Aabb box, Vec3d by) => new(box.MinX + by.X, box.MinY + by.Y, box.MinZ + by.Z, box.MaxX + by.X, box.MaxY + by.Y, box.MaxZ + by.Z);

    private static double Volume(Aabb box) => (box.MaxX - box.MinX) * (box.MaxY - box.MinY) * (box.MaxZ - box.MinZ);

    private static bool Contains(Aabb box, Vec3d point) =>
        point.X > box.MinX && point.X < box.MaxX && point.Y > box.MinY && point.Y < box.MaxY && point.Z > box.MinZ && point.Z < box.MaxZ;
}
