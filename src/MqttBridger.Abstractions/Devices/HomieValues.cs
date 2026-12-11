using System.Globalization;
using System.Text.Json;
using System.Xml;

namespace MqttBridger.Devices;

/// <summary>
/// Converts between CLR values and Homie 5 payload strings, and validates payloads against a property format.
/// </summary>
public static class HomieValues
{
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    public static HomieDatatype InferDatatype(Type type)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;

        if (type.IsEnum)
        {
            return HomieDatatype.Enum;
        }

        return Type.GetTypeCode(type) switch
        {
            TypeCode.Byte or TypeCode.SByte or TypeCode.Int16 or TypeCode.UInt16
                or TypeCode.Int32 or TypeCode.UInt32 or TypeCode.Int64 => HomieDatatype.Integer,
            TypeCode.Single or TypeCode.Double or TypeCode.Decimal => HomieDatatype.Float,
            TypeCode.Boolean => HomieDatatype.Boolean,
            TypeCode.String => HomieDatatype.String,
            TypeCode.DateTime => HomieDatatype.Datetime,
            _ when type == typeof(DateTimeOffset) => HomieDatatype.Datetime,
            _ when type == typeof(TimeSpan) => HomieDatatype.Duration,
            _ when type == typeof(HomieColor) => HomieDatatype.Color,
            _ when type == typeof(JsonElement) => HomieDatatype.Json,
            _ => throw new NotSupportedException($"Type '{type.Name}' cannot be mapped to a Homie datatype."),
        };
    }

    /// <summary>
    /// The Homie enum format for a CLR enum: its member names in kebab-case, comma separated.
    /// </summary>
    public static string EnumFormat(Type enumType) =>
        string.Join(',', Enum.GetNames(Nullable.GetUnderlyingType(enumType) ?? enumType).Select(HomieId.Normalize));

    public static string Format(object? value)
    {
        return value switch
        {
            null => string.Empty,
            bool b => b ? "true" : "false",
            float f => f.ToString("R", Invariant),
            double d => d.ToString("R", Invariant),
            decimal m => m.ToString(Invariant),
            Enum e => HomieId.Normalize(e.ToString()),
            DateTime dt => dt.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ", Invariant),
            DateTimeOffset dto => dto.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ", Invariant),
            TimeSpan ts => XmlConvert.ToString(ts),
            JsonElement json => json.GetRawText(),
            IFormattable formattable => formattable.ToString(null, Invariant),
            _ => value.ToString() ?? string.Empty,
        };
    }

    public static bool TryParse(string payload, Type type, HomieDatatype datatype, string? format, out object? value, out string? error)
    {
        value = null;
        error = null;
        type = Nullable.GetUnderlyingType(type) ?? type;

        try
        {
            switch (datatype)
            {
                case HomieDatatype.Integer:
                    if (!long.TryParse(payload, NumberStyles.Integer, Invariant, out var integer))
                    {
                        error = "not an integer";
                        return false;
                    }

                    if (!TryApplyRange(integer, format, isInteger: true, out var roundedInteger, out error))
                    {
                        return false;
                    }

                    value = Convert.ChangeType((long)roundedInteger, type, Invariant);
                    return true;

                case HomieDatatype.Float:
                    if (!double.TryParse(payload, NumberStyles.Float, Invariant, out var number) || !double.IsFinite(number))
                    {
                        error = "not a float";
                        return false;
                    }

                    if (!TryApplyRange(number, format, isInteger: false, out var roundedNumber, out error))
                    {
                        return false;
                    }

                    value = Convert.ChangeType(roundedNumber, type, Invariant);
                    return true;

                case HomieDatatype.Boolean:
                    if (payload is not ("true" or "false"))
                    {
                        error = "boolean must be 'true' or 'false'";
                        return false;
                    }

                    value = payload == "true";
                    return true;

                case HomieDatatype.Enum:
                    return TryParseEnum(payload, type, format, out value, out error);

                case HomieDatatype.Color:
                    if (!HomieColor.TryParse(payload, out var color))
                    {
                        error = "invalid color";
                        return false;
                    }

                    value = color;
                    return true;

                case HomieDatatype.Datetime:
                    if (!DateTimeOffset.TryParse(payload, Invariant, DateTimeStyles.AssumeUniversal, out var dto))
                    {
                        error = "invalid ISO 8601 datetime";
                        return false;
                    }

                    value = type == typeof(DateTime) ? dto.UtcDateTime : dto;
                    return true;

                case HomieDatatype.Duration:
                    value = XmlConvert.ToTimeSpan(payload);
                    return true;

                case HomieDatatype.Json:
                    using (var document = JsonDocument.Parse(payload))
                    {
                        value = document.RootElement.Clone();
                    }

                    return true;

                default:
                    value = payload;
                    return true;
            }
        }
        catch (Exception ex) when (ex is FormatException or JsonException or OverflowException or InvalidCastException)
        {
            error = ex.Message;
            return false;
        }
    }

    private static bool TryParseEnum(string payload, Type type, string? format, out object? value, out string? error)
    {
        value = null;
        error = null;

        if (type.IsEnum)
        {
            foreach (var name in Enum.GetNames(type))
            {
                if (HomieId.Normalize(name) == payload)
                {
                    value = Enum.Parse(type, name);
                    return true;
                }
            }

            error = $"'{payload}' is not one of: {EnumFormat(type)}";
            return false;
        }

        var allowed = (format ?? string.Empty).Split(',');
        if (!allowed.Contains(payload, StringComparer.Ordinal))
        {
            error = $"'{payload}' is not one of: {format}";
            return false;
        }

        value = payload;
        return true;
    }

    /// <summary>
    /// Applies a Homie numeric format <c>[min]:[max][:step]</c>: rejects out-of-range values and rounds to the step.
    /// </summary>
    private static bool TryApplyRange(double input, string? format, bool isInteger, out double result, out string? error)
    {
        result = input;
        error = null;

        if (string.IsNullOrWhiteSpace(format))
        {
            return true;
        }

        var parts = format.Split(':');
        double? min = parts.Length > 0 ? ParseOptional(parts[0]) : null;
        double? max = parts.Length > 1 ? ParseOptional(parts[1]) : null;
        double? step = parts.Length > 2 ? ParseOptional(parts[2]) : null;

        if (step is > 0)
        {
            var origin = min ?? max ?? 0;
            result = origin + Math.Round((input - origin) / step.Value) * step.Value;
        }

        if (isInteger)
        {
            result = Math.Round(result);
        }

        if (result < min || result > max)
        {
            error = $"{input.ToString(Invariant)} is outside {format}";
            return false;
        }

        return true;
    }

    private static double? ParseOptional(string text) =>
        double.TryParse(text, NumberStyles.Float, Invariant, out var value) ? value : null;

    public static string RangeFormat(double? min, double? max, double? step)
    {
        var text = $"{min?.ToString(Invariant)}:{max?.ToString(Invariant)}";
        return step is null ? text : $"{text}:{step.Value.ToString(Invariant)}";
    }
}
