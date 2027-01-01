using System;
using System.Net;
using System.Numerics;
using Dalamud.Configuration;

namespace DalamudIoT;

[Serializable]
public sealed class Settings : IPluginConfiguration
{
    public int Version { get; set; } = 1;
    public bool Direct = true;
    public string Address = "";
    public string LightName = "Onboard RGB";
    public string SonarLightName = "";
    public bool Duty = true;
    public bool Sonar = true;
    public bool ShowHuntParty;
    public bool AutoTravel;
    public bool AutoLocation;
    public bool AutoJoinHunt;
    public bool AutoMap;
    public bool AutoPaladin; // Legacy v2 configuration only.
    public uint PreferredJob;
    public bool AutoStance;
    public bool AutoMount;
    public Vector3 DutyColor = Vector3.UnitY;
    public Vector3 SonarColor = new(0, 0.5f, 1);
    public int Brightness = 10;
    public int Seconds = 5;

    internal Settings Copy() => (Settings)MemberwiseClone();

    internal void Upgrade()
    {
        if (Version < 2) AutoLocation = AutoTravel;
        if (Version >= 3) return;
        if (AutoPaladin)
        {
            PreferredJob = 19;
            AutoStance = true;
            AutoPaladin = false;
        }
        Version = 3;
    }

    internal void UseCorners()
    {
        LightName = "Matrix Top Left";
        SonarLightName = "Matrix Top Right";
    }

    internal Uri? Flash(bool sonar, int? seconds = null, bool pulled = false)
    {
        if (!Direct)
            return new Uri($"http://127.0.0.1:43172/v1/{(sonar ? "sonar" : "duty")}/turn_on");
        var name = sonar && !string.IsNullOrWhiteSpace(SonarLightName) ? SonarLightName : LightName;
        if (string.IsNullOrWhiteSpace(name) || name.Trim() is "." or ".." ||
            name.Contains('/') || !IPAddress.TryParse(Address.Trim(), out var ip) ||
            ip.GetAddressBytes() is not ([10, _, _, _] or [192, 168, _, _] or [172, >= 16 and <= 31, _, _]))
            return null;

        var color = pulled ? new Vector3(1, 0.5f, 0) : sonar ? SonarColor : DutyColor;
        static int Byte(float value) => (int)MathF.Round(Math.Clamp(value, 0, 1) * 255);
        var brightness = Byte(Math.Clamp(Brightness, 1, 100) / 100f);
        return new Uri($"http://{ip}/light/{Uri.EscapeDataString(name.Trim())}/turn_on?r={Byte(color.X)}&g={Byte(color.Y)}&b={Byte(color.Z)}&brightness={brightness}&flash={Math.Clamp(seconds ?? Seconds, 1, 60)}");
    }
}
