using System.Collections.Generic;
using System.Numerics;
using Dalamud.Configuration;

namespace LocalWorld;

public class PropEntry
{
    public string ModelPath { get; set; } = string.Empty;
    public float X { get; set; }
    public float Y { get; set; }
    public float Z { get; set; }
    public float Rotation { get; set; }
    public float Scale    { get; set; } = 1.0f;
}

public class Scene
{
    public string Name { get; set; } = "Unnamed Scene";
    public ushort TerritoryId { get; set; }
    public List<PropEntry> Props { get; set; } = new();
}

public class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 1;
    public bool Enabled { get; set; } = true;
    public bool AutoLoadScenes { get; set; } = true;
    public List<Scene> Scenes { get; set; } = new();
}
