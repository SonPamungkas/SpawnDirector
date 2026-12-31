using System;
using BepInEx.Configuration;

namespace SpawnDirector
{
#pragma warning disable 0169, 0414, 0649
    internal sealed class ConfigurationManagerAttributes
    {
        public Action<ConfigEntryBase> CustomDrawer;
        public bool? HideDefaultButton;
        public bool? HideSettingName;
        public string DispName;
        public int? Order;
    }
}
