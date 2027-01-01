using Avalonia.Data.Converters;
using playroom.Models;

namespace playroom.Views;

/// <summary>Value converters for displaying RoomRole permission summaries in compiled XAML bindings.</summary>
public static class RoomRoleConverters
{
    // maps each RoomRole value to its derived capability summary
    public static readonly IValueConverter PermissionsSummary =
        new FuncValueConverter<RoomRole, string>(role => role.PermissionsSummary());
}
