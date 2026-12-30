namespace FinancialAppApi.Services;

/// <summary>
/// An edit is sent as the whole record, so one made on a phone that was offline used to put every
/// other field back to what that phone had last seen, undoing a change made on the web meanwhile.
/// </summary>
internal static class EditMerge
{
    /// <summary>
    /// Takes what the edit did not touch from the record as it is now. The properties in one group
    /// only make sense together, so they are kept or replaced as one.
    /// </summary>
    public static void KeepChangesMadeElsewhere<T>(T updated, T seen, T current, params string[][] groups)
        where T : class
    {
        foreach (var group in groups)
        {
            var properties = group.Select(name => typeof(T).GetProperty(name)
                ?? throw new ArgumentException($"{typeof(T).Name} has no property {name}.", nameof(groups))).ToList();
            if (!properties.All(property => Same(property.GetValue(updated), property.GetValue(seen)))) continue;
            foreach (var property in properties) property.SetValue(updated, property.GetValue(current));
        }
    }

    // A blank and a missing text are the same answer, whichever of the two a client writes.
    private static bool Same(object? left, object? right) =>
        left is string or null && right is string or null
            ? string.Equals((left as string)?.Trim() ?? "", (right as string)?.Trim() ?? "", StringComparison.Ordinal)
            : Equals(left, right);
}
