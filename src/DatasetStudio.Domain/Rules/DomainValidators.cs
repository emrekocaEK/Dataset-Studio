using System.Text.RegularExpressions;
using DatasetStudio.Domain.ValueObjects;

namespace DatasetStudio.Domain.Rules;

public static partial class DomainValidators
{
    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]{0,63}$")]
    private static partial Regex ColumnNameRegex();

    public static bool IsValidColumnName(string? name)
        => !string.IsNullOrWhiteSpace(name) && ColumnNameRegex().IsMatch(name);

    public static IReadOnlyList<string> ValidateColumns(IReadOnlyCollection<ColumnDefinition>? columns, bool allowEmpty = true)
    {
        var errors = new List<string>();
        if (columns is null)
        {
            errors.Add("Columns collection cannot be null.");
            return errors;
        }
        if (columns.Count == 0)
        {
            if (!allowEmpty)
                errors.Add("At least one column is required.");
            return errors;
        }
        if (columns.Count > 100)
        {
            errors.Add("At most 100 columns are allowed.");
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var col in columns)
        {
            if (!IsValidColumnName(col.Name))
                errors.Add($"Column name '{col.Name}' must match ^[A-Za-z_][A-Za-z0-9_]{{0,63}}$.");
            else if (!seen.Add(col.Name))
                errors.Add($"Duplicate column name '{col.Name}'.");
        }
        return errors;
    }

    public static bool AreSplitRatiosValid(double train, double validation, double test)
    {
        if (train < 0 || validation < 0 || test < 0)
            return false;
        return Math.Abs((train + validation + test) - 1.0) <= 0.001;
    }
}
