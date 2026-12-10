using Android.App;
using Android.Content.PM;
using Avalonia.Android;

namespace SimpleSSH.Android;

/// <summary>
/// Main Android activity hosting the Avalonia SingleView shell.
/// </summary>
[Activity(
    Label = "SimpleSSH",
    Theme = "@style/MyTheme.NoActionBar",
    Icon = "@drawable/icon",
    MainLauncher = true,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.UiMode)]
public class MainActivity : AvaloniaMainActivity
{
}
