namespace ECommerce.Application.Common;

/// <summary>
/// Parses enum values of query strings by name, ignoring case. Unlike
/// <see cref="Enum.TryParse{TEnum}(string, out TEnum)"/> it refuses numbers.
/// </summary>
public static class EnumNames
{
    public static bool TryParse<TEnum>(string name, out TEnum value)
        where TEnum : struct, Enum
    {
        foreach (var candidate in Enum.GetValues<TEnum>())
        {
            if (string.Equals(candidate.ToString(), name, StringComparison.OrdinalIgnoreCase))
            {
                value = candidate;
                return true;
            }
        }

        value = default;
        return false;
    }

    /// <summary>All names, for error messages.</summary>
    public static string List<TEnum>() where TEnum : struct, Enum =>
        string.Join(", ", Enum.GetNames<TEnum>());
}
