using Brio.Config;
using Brio.Game.GPose;
using Brio.UI.Windows;
using System;

namespace Brio.Services;

public class WelcomeService : IDisposable
{
    private readonly GPoseService _gPoseService;

    public WelcomeService(ConfigurationService configService, MainWindow mainWindow, UpdateWindow updateWindow, GPoseService gPoseService)
    {
        _gPoseService = gPoseService;

        // BillyBrio shows its own guide / what's new instead (BillyBrioWindow, when the main window opens),
        // so regular Brio's changelog no longer pops up by itself. It's still one click away from there.
        if(configService.Configuration.PopupKey != Configuration.CurrentPopupKey)
            configService.Configuration.PopupKey = Configuration.CurrentPopupKey;

        if(configService.Configuration.Interface.OpenBrioBehavior == OpenBrioBehavior.OnPluginStartup)
        {
            mainWindow.IsOpen = true;
        }

        #region Configuration Reestablishment

        bool save = configService.NewSettings || configService.Configuration.Version != Configuration.CurrentVersion;

        // Version 1
        if(configService.Configuration.Version == 1)
        {
            Brio.Log.Error($"Library sources need to be re-established! oldVerion:{configService.Configuration.Version} newVerion:{Configuration.CurrentVersion}");

            configService.Configuration.Library.Files.Clear();

            configService.Configuration.Library.ReEstablishDefaultPaths();

            configService.Configuration.Version = Configuration.CurrentVersion;

            Brio.Log.Warning($"Library sources have been re-established!");
        }

        if(configService.Configuration.Version <= 2)
        {

            configService.Configuration.Version = Configuration.CurrentVersion;
        }

        if(configService.Configuration.Version <= 4) // Brio 0.8.0
        {
            configService.Configuration.AutoSave.AutoSaveInterval = 60;
            configService.Configuration.AutoSave.MaxAutoSaves = 60;

            configService.Configuration.Version = Configuration.CurrentVersion;
        }

        configService.ApplyChange(save); // (writing the same settings again at every start only cost a hitch)

        #endregion

        _gPoseService.OnGPoseStateChange += GPoseService_OnGPoseStateChange;
    }

    private void GPoseService_OnGPoseStateChange(bool newState)
    {
        if(newState)
        {

        }
    }

    public void Dispose()
    {
        _gPoseService.OnGPoseStateChange -= GPoseService_OnGPoseStateChange;
        GC.SuppressFinalize(this);
    }
}
