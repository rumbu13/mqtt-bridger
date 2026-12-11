using System.Collections;
using System.ComponentModel.DataAnnotations;
using System.Reflection;

namespace MqttBridger.Host.Plugins;

/// <summary>
/// Evaluates DataAnnotations attributes on plugin options, recursing into nested objects and collections.
/// </summary>
/// <remarks>
/// <see cref="Validator"/> keeps a process-wide cache keyed by <see cref="Type"/>, which would keep every
/// plugin's AssemblyLoadContext alive forever. This validator reads the attributes directly and caches nothing.
/// </remarks>
internal static class OptionsValidator
{
    public static IReadOnlyList<string> Validate(object options)
    {
        var errors = new List<string>();
        Validate(options, prefix: string.Empty, errors, depth: 0);
        return errors;
    }

    private static void Validate(object instance, string prefix, List<string> errors, int depth)
    {
        if (depth > 10)
        {
            return;
        }

        foreach (var property in instance.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (property.GetIndexParameters().Length > 0 || !property.CanRead)
            {
                continue;
            }

            var value = property.GetValue(instance);
            var path = prefix + property.Name;
            var context = new ValidationContext(instance) { MemberName = property.Name, DisplayName = path };

            foreach (var attribute in property.GetCustomAttributes<ValidationAttribute>(inherit: true))
            {
                var result = attribute.GetValidationResult(value, context);
                if (result != ValidationResult.Success && result?.ErrorMessage is { } message)
                {
                    errors.Add(message);
                }
            }

            if (value is null || value is string || property.PropertyType.IsValueType)
            {
                continue;
            }

            if (value is IEnumerable items)
            {
                var index = 0;
                foreach (var item in items)
                {
                    if (item is not null && item is not string && !item.GetType().IsValueType)
                    {
                        Validate(item, $"{path}[{index}].", errors, depth + 1);
                    }

                    index++;
                }
            }
            else
            {
                Validate(value, path + ".", errors, depth + 1);
            }
        }

        if (instance is IValidatableObject validatable)
        {
            foreach (var result in validatable.Validate(new ValidationContext(instance)))
            {
                if (result.ErrorMessage is { } message)
                {
                    errors.Add(message);
                }
            }
        }
    }
}
