using System;
using System.Collections.Generic;
using VisualEQ.Database.Configuration;

namespace VisualEQ.Settings
{
    public class AppSettings
    {
        public DatabaseSettings Database { get; set; } = new DatabaseSettings
        {
            Server = "localhost",
            Port = 3306,
            Database = "",
            Username = "",
            Password = "",
            ConnectionTimeout = 10
        };

        public bool ShowPathGrids { get; set; } = true;
        public bool ShowDoors { get; set; } = true;
        // Every area NPCs wander in, not only that of the picked one.
        public bool ShowAreas { get; set; } = false;
        public bool ShowSpawnList { get; set; } = true;

        // Root of the user's EverQuest install that zones and models are read from.
        public string EqInstallPath { get; set; } = @"C:\Program Files (x86)\EverQuest";

        // The server's quests folder (one subfolder per zone). Grid Health reads it to find the grids
        // that quest scripts depend on. Never written to.
        public string QuestsPath { get; set; } = "";

        // Widths of the left panel (lists) and the right one (the picked thing), in ImGui units.
        public float SidebarWidth { get; set; } = 380f;
        public float DetailsWidth { get; set; } = 440f;

        // Most-recently-loaded zones (short names, e.g. "freporte"), newest first.
        // Populated on every successful LoadZoneFromMenu — used to render a
        // "Recent" section in MainMenuView so switching zones doesn't require
        // scrolling the full alphabetical list.
        public List<string> RecentZones { get; set; } = new List<string>();
        public const int RecentZonesMax = 8;

        // Spawn state markers — vertical colored lines above spawns (see SpawnMarkers).
        public bool ShowPlaceholderMarkers { get; set; } = true;
        public bool ShowDirtyMarkers { get; set; } = true;
        public bool ShowSelectedMarker { get; set; } = true;

        // Edit mode: when false (default), drag operations are disabled — the app is a viewer.
        // When true, spawns and grid waypoints can be dragged, edits accumulate in a per-zone
        // JSON buffer at %APPDATA%\VisualEQ\pending\<zone>.json until committed to DB.
        public bool EditModeEnabled { get; set; } = false;
    }
}
