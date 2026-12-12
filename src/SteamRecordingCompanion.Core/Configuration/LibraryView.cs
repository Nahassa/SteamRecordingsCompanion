namespace SteamRecordingCompanion.Core.Configuration;

/// <summary>How the main window lays out the clips.</summary>
public enum LibraryView
{
    /// <summary>Thumbnail tiles, as Steam's own Recordings view shows them.</summary>
    Grid,

    /// <summary>One row per clip, with its name and details.</summary>
    List,

    /// <summary>One row per recording session, its matches summarised and its clips beside them.</summary>
    Sessions,
}

/// <summary>Which view the main window opens in.</summary>
public enum StartupView
{
    /// <summary>Whichever view was in use when the app was last closed.</summary>
    LastUsed,

    /// <summary>Always the grid, whatever was used last.</summary>
    Grid,

    /// <summary>Always the list, whatever was used last.</summary>
    List,

    /// <summary>Always the sessions, whatever was used last.</summary>
    Sessions,
}
