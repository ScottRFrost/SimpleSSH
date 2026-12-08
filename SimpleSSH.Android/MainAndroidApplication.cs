using System;
using Android.App;
using Android.Runtime;
using Avalonia;
using Avalonia.Android;

namespace SimpleSSH.Android;

[Application]
public class MainAndroidApplication : AvaloniaAndroidApplication<SimpleSSH.App>
{
    public MainAndroidApplication(IntPtr javaReference, JniHandleOwnership transfer)
        : base(javaReference, transfer)
    {
    }

    protected override AppBuilder CustomizeAppBuilder(AppBuilder builder)
    {
        return base.CustomizeAppBuilder(builder)
            .WithInterFont();
    }
}
