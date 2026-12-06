namespace ComplexTweaks.IPC;

public abstract class BaseIPC(string name, string? repo = null) {
    public string Name { get; } = name;
    public string? Repo { get; } = repo;
    public bool IsLoaded => Svc.Interface.InstalledPlugins.Any(p => p.InternalName == Name && p.IsLoaded);

    protected const string Dynamis = "https://puni.sh/api/repository/";
    protected const string Punish = "https://love.puni.sh/ment.json";
    protected const string Nightmare = "https://github.com/NightmareXIV/MyDalamudPlugins/raw/main/pluginmaster.json";
    protected const string Kawaii = Dynamis + "kawaii";
    protected const string Veyn = Dynamis + "veyn";
    protected const string Vera = Dynamis + "vera";
    protected const string Croizat = Dynamis + "croizat";
}
