using System.Globalization;

namespace MqttBridger.Devices;

public enum HomieColorSpace
{
    Rgb,
    Hsv,
    Xyz,
}

/// <summary>
/// A Homie <c>color</c> value, e.g. <c>rgb,255,128,0</c>.
/// </summary>
public readonly record struct HomieColor(HomieColorSpace Space, double A, double B, double C)
{
    public static HomieColor Rgb(int red, int green, int blue) => new(HomieColorSpace.Rgb, red, green, blue);

    public static HomieColor Hsv(int hue, int saturation, int value) => new(HomieColorSpace.Hsv, hue, saturation, value);

    public override string ToString()
    {
        var space = Space.ToString().ToLowerInvariant();
        return Space == HomieColorSpace.Xyz
            ? string.Create(CultureInfo.InvariantCulture, $"{space},{A},{B}")
            : string.Create(CultureInfo.InvariantCulture, $"{space},{(int)A},{(int)B},{(int)C}");
    }

    public static bool TryParse(string text, out HomieColor color)
    {
        color = default;
        var parts = text.Split(',');

        if (parts.Length < 3 || !Enum.TryParse<HomieColorSpace>(parts[0], ignoreCase: true, out var space))
        {
            return false;
        }

        var expected = space == HomieColorSpace.Xyz ? 3 : 4;
        if (parts.Length != expected)
        {
            return false;
        }

        var values = new double[3];
        for (var i = 1; i < parts.Length; i++)
        {
            if (!double.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out values[i - 1]))
            {
                return false;
            }
        }

        if (space == HomieColorSpace.Xyz)
        {
            values[2] = 1 - values[0] - values[1];
        }

        color = new HomieColor(space, values[0], values[1], values[2]);
        return true;
    }
}
