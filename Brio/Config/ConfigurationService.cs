using Brio.UI.Theming;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using System;
using System.Reflection;

namespace Brio.Config;

public class ConfigurationService : IDisposable
{

    public const string WorldOfEtheirysRepo = "https://raw.githubusercontent.com/etheirys/worldofetheirys/main/repo.json";
    public const string SeaOfStarsRepo = "https://raw.githubusercontent.com/ottermandias/seaofstars/main/repo.json";
    public const string BrioRepo = "https://raw.githubusercontent.com/etheirys/brio/main/repo.json";

    public Configuration Configuration { get; private set; } = null!;

    private readonly IDalamudPluginInterface _pluginInterface;

    public delegate void OnConfigurationChangedDelegate();
    public event OnConfigurationChangedDelegate? OnConfigurationChanged;

    public static ConfigurationService Instance { get; private set; } = null!;

    public string ConfigDirectory => _pluginInterface.ConfigDirectory.FullName;

    public ConfigurationService(IDalamudPluginInterface pluginInterface, IFramework framework)
    {
        Instance = this;
        _framework = framework;
        _framework.Update += OnUpdate;
        _pluginInterface = pluginInterface;

        CopySettingsFromRegularBrio(pluginInterface);

        try
        {
            Configuration = _pluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
        }
        catch(Exception ex)
        {
            Brio.Log.Error(ex, "Couldn't read the settings file, starting with default settings.");
            Configuration = new Configuration();
            try // the next save would write over it, and there may be something left to rescue
            {
                if(_pluginInterface.ConfigFile.Exists)
                    System.IO.File.Copy(_pluginInterface.ConfigFile.FullName, _pluginInterface.ConfigFile.FullName + ".broken", true);
            }
            catch(Exception copyEx)
            {
                Brio.Log.Warning(copyEx, "Couldn't keep a copy of the damaged settings file.");
            }
        }

        // The new look: move Brio's default theme over to BillyBrio's. Anyone who picked a theme keeps it.
        var appearance = Configuration.Appearance;
        if(appearance.LookVersion < 1)
        {
            appearance.LookVersion = 1;
            if(appearance.Theme == "Brio Dark")
                appearance.Theme = Colorways.Midnight.Name;
            appearance.WindowOpacity = 0.90f;
        }

        ThemeManager.SetThemeByName(appearance.Theme);
    }

    /// <summary>
    /// BillyBrio has its own plugin name, so its settings live in their own place.
    /// The first time it starts, it copies regular Brio's settings, projects, presets and library over
    /// (regular Brio's own files are left untouched).
    /// </summary>
    private static void CopySettingsFromRegularBrio(IDalamudPluginInterface pluginInterface)
    {
        try
        {
            var myFolder = pluginInterface.ConfigDirectory;          // ...\pluginConfigs\BillyBrio
            var configsRoot = myFolder.Parent;                        // ...\pluginConfigs
            if(configsRoot is null)
                return;

            var myFile = System.IO.Path.Combine(configsRoot.FullName, pluginInterface.InternalName + ".json");
            if(System.IO.File.Exists(myFile))
                return; // already set up (or already copied)

            var brioFile = System.IO.Path.Combine(configsRoot.FullName, "Brio.json");
            var brioFolder = System.IO.Path.Combine(configsRoot.FullName, "Brio");

            if(System.IO.File.Exists(brioFile))
            {
                // The settings file names the plugin's DLL ("Brio.Config.Configuration, Brio"); point it at BillyBrio.
                var text = System.IO.File.ReadAllText(brioFile);
                text = System.Text.RegularExpressions.Regex.Replace(text, "(\"\\$type\"\\s*:\\s*\"[^\"]*?), Brio\"", "$1, BillyBrio\"");
                System.IO.File.WriteAllText(myFile, text);
            }

            if(System.IO.Directory.Exists(brioFolder))
                CopyFolder(brioFolder, myFolder.FullName);

            Brio.Log.Info("Copied regular Brio's settings into BillyBrio.");
        }
        catch(Exception ex)
        {
            Brio.Log.Warning(ex, "Couldn't copy regular Brio's settings; starting fresh.");
        }
    }

    private static void CopyFolder(string from, string to)
    {
        System.IO.Directory.CreateDirectory(to);
        foreach(var file in System.IO.Directory.GetFiles(from))
        {
            var target = System.IO.Path.Combine(to, System.IO.Path.GetFileName(file));
            if(!System.IO.File.Exists(target))
                System.IO.File.Copy(file, target);
        }
        foreach(var dir in System.IO.Directory.GetDirectories(from))
            CopyFolder(dir, System.IO.Path.Combine(to, System.IO.Path.GetFileName(dir)));
    }

    private readonly IFramework _framework;
    private long _changedAt, _firstChangeAt; // 0: nothing to write

    /// <summary>
    /// Writes the settings half a second after the last change. Dragging a slider changes them many
    /// times a second, and writing the whole file every time made it stutter.
    /// </summary>
    public void Save()
    {
        long now = Math.Max(1, Environment.TickCount64);
        System.Threading.Interlocked.CompareExchange(ref _firstChangeAt, now, 0);
        System.Threading.Interlocked.Exchange(ref _changedAt, now);
    }

    private void OnUpdate(IFramework framework)
    {
        long changed = System.Threading.Interlocked.Read(ref _changedAt);
        if(changed == 0)
            return;

        long now = Environment.TickCount64;
        if(now - changed >= 500 || now - System.Threading.Interlocked.Read(ref _firstChangeAt) >= 5000)
            SaveNow();
    }

    private void SaveNow()
    {
        System.Threading.Interlocked.Exchange(ref _changedAt, 0);
        System.Threading.Interlocked.Exchange(ref _firstChangeAt, 0);
        try
        {
            _pluginInterface.SavePluginConfig(Configuration);
        }
        catch(Exception ex)
        {
            Brio.Log.Error(ex, "Couldn't write the settings file.");
        }
    }

    public void ApplyChange(bool save = true)
    {
        if(save)
            Save();

        OnConfigurationChanged?.Invoke();
    }

    public void Reset()
    {
        var had = Configuration.Interface;
        Configuration = new Configuration();

        // Things you made aren't settings, and the game's own volume and quality still have to go back.
        Configuration.Interface.SavedFaceSliders = had.SavedFaceSliders;
        Configuration.Interface.SavedParticleLooks = had.SavedParticleLooks;
        Configuration.Interface.MutedOtherSoundSaved = had.MutedOtherSoundSaved;
        Configuration.Interface.PosingQualitySavedScale = had.PosingQualitySavedScale;
        Configuration.Interface.PosingQualitySavedDynamic = had.PosingQualitySavedDynamic;
        global::Brio.UI.Theming.ThemeManager.SetThemeByName(Configuration.Appearance.Theme);

        ApplyChange();
    }

    public void Dispose()
    {
        _framework.Update -= OnUpdate;
        global::Brio.Core.BeforeView.EndAll(onlySettings: true);
        SaveNow();
    }

    public static void OpenConfigFolder(IDalamudPluginInterface pluginInterface)
    {
        try
        {
            var path = pluginInterface.ConfigDirectory.FullName;

            if(!System.IO.Directory.Exists(path))
                System.IO.Directory.CreateDirectory(path);

            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo()
            {
                FileName = path,
                UseShellExecute = true,
                Verb = "open"
            });
        }
        catch(Exception ex)
        {
            Brio.Log.Error($"Failed to open config folder: {ex}");
        }
    }

#if DEBUG
    private static bool s_isDebug => true;
#else
    private static bool s_isDebug => false;
#endif

    public static readonly string s_version = typeof(Brio).Assembly.GetName().Version?.ToString() ?? "(Unknown Version)";

    public bool IsDebug => s_isDebug || Configuration.ForceDebug;
    public string Version => IsDebug ? "(Debug)" : $"v{s_version}";
    public string CommitHash => GetType().Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "Unknown";

    public bool IsFromTrustedSource => !IsDebug || IsTrustedRepo(_pluginInterface);

    private static bool IsTrustedRepo(IDalamudPluginInterface pi) =>
        pi.SourceRepository?.Trim().ToLowerInvariant() switch
        {
            null => false,
            WorldOfEtheirysRepo => true,
            SeaOfStarsRepo => true,
            BrioRepo => true,
            _ => false,
        };
}
