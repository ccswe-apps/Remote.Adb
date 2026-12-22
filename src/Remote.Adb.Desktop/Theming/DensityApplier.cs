using Avalonia;
using CCSWE.Avalonia.Material;
using Remote.Adb.Core.Settings;

namespace Remote.Adb.Desktop.Theming;

/// <inheritdoc cref="IDensityApplier"/>
public sealed class DensityApplier : IDensityApplier
{
    public void Apply(AppDensity density)
    {
        if (Application.Current is { } app)
        {
            MaterialTheme.SetDensityStyle(app, ToStyle(density));
        }
    }

    private static DensityStyle ToStyle(AppDensity density) => density switch
    {
        AppDensity.Compact => DensityStyle.Compact,
        _ => DensityStyle.Normal,
    };
}
