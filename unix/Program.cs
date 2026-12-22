using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Themes.Fluent;
using Avalonia.Styling;

namespace Coroxy;

sealed class Program:Application {
    public static string Preview;
    [STAThread]
    public static int Main(string[] args){
        try{
            Platform.Init();
            if(args.Length>0){
                switch(args[0]){
                    case "--agent":return UnixService.Run(args.Contains("--service"));
                    case "--codex":return Platform.LaunchCli(args.Skip(1).ToArray());
                    case "--status":
                        var health=Platform.Health();
                        Console.WriteLine($"Coroxy 2.2.1 | {RuntimeInformation.RuntimeIdentifier} | agent={Platform.Active(health)} | ready={Platform.Ready()} | auto={Platform.Enabled}");
                        return Platform.Ready()?0:1;
                    case "--self-test":return Diagnostics.Test();
                    case "--preview" when args.Length==2:Preview=args[1];break;
                    case "--version":Console.WriteLine("Coroxy 2.2.1 "+RuntimeInformation.RuntimeIdentifier);return 0;
                    default:if(!args[0].StartsWith("-psn_"))return 2;break;
                }
            }
            if(Preview==null){Platform.Private(Platform.Folder);Platform.Ensure();}
            return AppBuilder.Configure<Program>().UsePlatformDetect().StartWithClassicDesktopLifetime(Array.Empty<string>());
        }catch(Exception e){
            Console.Error.WriteLine("Coroxy · "+(e is IOException||e is InvalidOperationException?e.Message:e.GetType().Name));return 1;
        }
    }
    public override void Initialize(){
        RequestedThemeVariant=ThemeVariant.Light;
        Styles.Add(new FluentTheme());
    }
    public override void OnFrameworkInitializationCompleted(){
        if(ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)desktop.MainWindow=new Dashboard();
        base.OnFrameworkInitializationCompleted();
    }
}
