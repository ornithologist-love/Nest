using System.Globalization;

namespace HeronUAssetDiff.Core;

internal static class DiffNumeric
{
    private const double Tolerance = 1e-4;
    private const double DegreesPerRadian = 180 / Math.PI;
    private const double UnrealSingularityThreshold = 0.4999995;
    private static readonly string[] RotatorAxes = ["Pitch", "Yaw", "Roll"];

    public static bool Equal(SnapshotValueKind kind, IReadOnlyList<double> left, IReadOnlyList<double> right, bool exact)
    {
        if (left.SequenceEqual(right)) return true;
        if (left.Count != right.Count) return false;

        if (kind == SnapshotValueKind.Quaternion && left.Count == 4)
        {
            if (left.Zip(right).All(pair => pair.First == -pair.Second)) return true;
            return !exact && NormalizeQuaternion(left) is { } a && NormalizeQuaternion(right) is { } b
                && AngularDistance(a, b) <= Tolerance;
        }

        var limit = exact ? 0 : Tolerance;
        return left.Zip(right).All(pair => Math.Abs(Difference(kind, pair.First, pair.Second)) <= limit);
    }

    public static string? Display(SnapshotField? field, bool exact)
    {
        if (field?.Numbers is not { Count: > 0 } numbers) return field?.Value;
        if (Rotation(field.Kind, numbers) is { } rotation)
            return string.Join(", ", RotatorAxes.Zip(rotation).Select(pair => $"{pair.First} {Format(pair.Second, exact)}°"));
        return numbers.Count == 1 && field.Kind == SnapshotValueKind.Number
            ? Format(numbers[0], exact)
            : "(" + string.Join(", ", numbers.Select(value => Format(value, exact))) + ")";
    }

    public static string? Delta(SnapshotField? left, SnapshotField? right, bool exact)
    {
        if (left?.Numbers is not { Count: > 0 } a || right?.Numbers is not { } b
            || left.Kind != right.Kind || a.Count != b.Count)
            return null;

        var limit = exact ? 0 : Tolerance;
        if (left.Kind is SnapshotValueKind.Quaternion or SnapshotValueKind.Euler)
        {
            var from = Rotation(left.Kind, a);
            var to = Rotation(right.Kind, b);
            if (from == null || to == null) return null;
            var axes = RotatorAxes.Zip(from.Zip(to, AngleDelta))
                .Where(pair => Math.Abs(pair.Second) > limit)
                .Select(pair => $"{pair.First} {Signed(pair.Second, exact)}°").ToArray();
            if (axes.Length != 0) return string.Join(", ", axes);
            if (left.Kind == SnapshotValueKind.Quaternion
                && NormalizeQuaternion(a) is { } qa && NormalizeQuaternion(b) is { } qb)
            {
                var angle = AngularDistance(qa, qb);
                if (angle > limit) return Format(angle, exact) + "°";
            }
            return null;
        }

        var differences = a.Zip(b, (from, to) => Difference(left.Kind, from, to)).ToArray();
        if (!differences.All(double.IsFinite)) return null;
        var terms = differences.Select(value => Signed(value, exact)).ToArray();
        var delta = terms.Length == 1 && left.Kind == SnapshotValueKind.Number
            ? terms[0] : "(" + string.Join(", ", terms) + ")";
        return left.Key.EndsWith(" (cm)", StringComparison.Ordinal) ? delta + " cm" : delta;
    }

    private static double Difference(SnapshotValueKind kind, double left, double right) =>
        kind == SnapshotValueKind.Euler ? AngleDelta(left, right) : right - left;

    private static double AngleDelta(double left, double right) => WrapDegrees(WrapDegrees(right) - WrapDegrees(left));

    // Same interval as Unreal's FRotator::NormalizeAxis.
    private static double WrapDegrees(double value)
    {
        var angle = value % 360;
        if (angle <= -180) return angle + 360;
        return angle > 180 ? angle - 360 : angle;
    }

    private static double[]? Rotation(SnapshotValueKind kind, IReadOnlyList<double> value)
    {
        if (kind == SnapshotValueKind.Euler && value.Count == 3) return value.Select(WrapDegrees).ToArray();
        if (kind != SnapshotValueKind.Quaternion || NormalizeQuaternion(value) is not { } quaternion) return null;

        // Unreal's FQuat::Rotator uses Z*X - W*Y and returns Pitch/Yaw/Roll in this order.
        var (x, y, z, w) = quaternion;
        var singularity = z * x - w * y;
        var yaw = Math.Atan2(2 * (w * z + x * y), 1 - 2 * (y * y + z * z)) * DegreesPerRadian;
        var twiceX = 2 * Math.Atan2(x, w) * DegreesPerRadian;
        if (singularity < -UnrealSingularityThreshold) return [-90, yaw, WrapDegrees(-yaw - twiceX)];
        if (singularity > UnrealSingularityThreshold) return [90, yaw, WrapDegrees(yaw - twiceX)];

        var pitch = Math.Asin(Math.Clamp(2 * singularity, -1, 1)) * DegreesPerRadian;
        var roll = Math.Atan2(-2 * (w * x + y * z), 1 - 2 * (x * x + y * y)) * DegreesPerRadian;
        return [pitch, yaw, roll];
    }

    private static Quaternion? NormalizeQuaternion(IReadOnlyList<double> values)
    {
        if (values.Count != 4 || !values.All(double.IsFinite)) return null;
        var max = values.Max(value => Math.Abs(value));
        if (max == 0) return null;
        var x = values[0] / max;
        var y = values[1] / max;
        var z = values[2] / max;
        var w = values[3] / max;
        var length = Math.Sqrt(x * x + y * y + z * z + w * w);
        return new(x / length, y / length, z / length, w / length);
    }

    private static double AngularDistance(Quaternion a, Quaternion b)
    {
        var sign = a.X * b.X + a.Y * b.Y + a.Z * b.Z + a.W * b.W < 0 ? -1 : 1;
        var dx = a.X - sign * b.X;
        var dy = a.Y - sign * b.Y;
        var dz = a.Z - sign * b.Z;
        var dw = a.W - sign * b.W;
        // The chord of unit quaternions retains precision for small rotations.
        return 4 * Math.Asin(Math.Min(1, Math.Sqrt(dx * dx + dy * dy + dz * dz + dw * dw) / 2))
            * DegreesPerRadian;
    }

    private static string Format(double value, bool exact) => (value == 0 ? 0d : value)
        .ToString(exact ? "R" : "0.####", CultureInfo.InvariantCulture);

    private static string Signed(double value, bool exact)
    {
        var displayed = Format(value, exact);
        return displayed is "0" or "-0" ? "0" : value > 0 ? "+" + displayed : displayed;
    }

    private readonly record struct Quaternion(double X, double Y, double Z, double W);
}
