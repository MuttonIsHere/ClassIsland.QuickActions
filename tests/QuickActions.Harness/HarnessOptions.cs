using System;
using ClassIsland.QuickActions.Settings;

namespace QuickActions.Harness;

internal sealed class HarnessOptions
{
    public SidebarEdge Edge { get; private set; } = SidebarEdge.Left;
    public bool StartExpanded { get; private set; }
    public bool AutoHide { get; private set; } = true;
    public int ExpandDurationMs { get; private set; }
    public bool SelfTestSystem { get; private set; }
    public int MuteHoldMs { get; private set; }
    public int SelfTestLockSeconds { get; private set; }
    public bool InjectHotkey { get; private set; } = true;
    public string? InkOutputPath { get; private set; }
    public int ShowWhiteboardMs { get; private set; }
    public bool SelfTestWhiteboard { get; private set; }
    public string? WhiteboardShotPath { get; private set; }
    public bool SelfTestMedia { get; private set; }
    public bool MediaLive { get; private set; }
    public int MediaCycleModes { get; private set; }
    public double MediaSeekRatio { get; private set; } = -1;
    public string? MediaLaunch { get; private set; }
    public string? MediaShuffle { get; private set; }
    public string? MediaSourceExpect { get; private set; }
    public bool ShowMediaCard { get; private set; }
    public bool ShowMarquee { get; private set; }
    public bool ShowSpotlight { get; private set; }
    public bool ShowTimer { get; private set; }
    public bool SelfTestScreenshot { get; private set; }
    public bool SelfTestMuteGuard { get; private set; }
    public bool SelfTestSlide { get; private set; }
    public bool SelfTestSeewo { get; private set; }
    public bool SelfTestEcosystem { get; private set; }
    public string? SlideFile { get; private set; }
    public bool SlideExit { get; private set; }
    public bool SlideSpeed { get; private set; }
    public string? EcoRoot { get; private set; }
    public int HoldMediaMs { get; private set; } = 9000;
    public bool Backdrop { get; private set; } = true;
    public string? LogPath { get; private set; }
    public string? ConfigFolder { get; private set; }
    public string? IconPath { get; private set; }
    public int ExpandAfterMs { get; private set; } = -1;
    public int CollapseAfterMs { get; private set; } = -1;

    public static HarnessOptions Parse(string[] args)
    {
        var options = new HarnessOptions();

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i].ToLowerInvariant())
            {
                case "--edge":
                    options.Edge = i + 1 < args.Length && args[i + 1].Equals("right", StringComparison.OrdinalIgnoreCase)
                        ? SidebarEdge.Right
                        : SidebarEdge.Left;
                    i++;
                    break;
                case "--expanded":
                    options.StartExpanded = true;
                    break;
                case "--no-backdrop":
                    options.Backdrop = false;
                    break;
                case "--no-auto-hide":
                    options.AutoHide = false;
                    break;
                case "--selftest-system":
                    options.SelfTestSystem = true;
                    break;
                case "--selftest-lock":
                    if (i + 1 < args.Length && int.TryParse(args[++i], out var lockSeconds)) options.SelfTestLockSeconds = lockSeconds;
                    break;
                case "--selftest-ink":
                    if (i + 1 < args.Length) options.InkOutputPath = args[++i];
                    break;
                case "--hold-media":
                    if (i + 1 < args.Length && int.TryParse(args[++i], out var holdMs)) options.HoldMediaMs = holdMs;
                    break;

                case "--eco-root":
                    if (i + 1 < args.Length) options.EcoRoot = args[++i];
                    break;

                case "--slide-speed":
                    options.SlideSpeed = true;
                    break;

                case "--slide-exit":
                    options.SlideExit = true;
                    break;

                case "--slide-file":
                    if (i + 1 < args.Length) options.SlideFile = args[++i];
                    break;

                case "--selftest-ecosystem":
                    options.SelfTestEcosystem = true;
                    break;

                case "--selftest-slide":
                    options.SelfTestSlide = true;
                    break;
                case "--selftest-seewo":
                    options.SelfTestSeewo = true;
                    break;
                case "--selftest-mute-guard":
                    options.SelfTestMuteGuard = true;
                    break;
                case "--show-media-card":
                    options.ShowMediaCard = true;
                    break;
                case "--show-marquee":
                    options.ShowMarquee = true;
                    break;
                case "--show-spotlight":
                    options.ShowSpotlight = true;
                    break;
                case "--show-timer":
                    options.ShowTimer = true;
                    break;
                case "--selftest-screenshot":
                    options.SelfTestScreenshot = true;
                    break;
                case "--selftest-media":
                    options.SelfTestMedia = true;
                    break;
                case "--media-live":
                    options.MediaLive = true;
                    break;
                case "--media-cycle-modes":
                    if (i + 1 < args.Length && int.TryParse(args[++i], out var cycles)) options.MediaCycleModes = cycles;
                    break;
                case "--media-seek-ratio":
                    if (i + 1 < args.Length && double.TryParse(args[++i], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var seekRatio)) options.MediaSeekRatio = seekRatio;
                    break;
                case "--media-launch":
                    if (i + 1 < args.Length) options.MediaLaunch = args[++i];
                    break;
                case "--media-shuffle":
                    if (i + 1 < args.Length) options.MediaShuffle = args[++i];
                    break;
                case "--selftest-whiteboard":
                    options.SelfTestWhiteboard = true;
                    break;
                case "--whiteboard-shot":
                    if (i + 1 < args.Length) options.WhiteboardShotPath = args[++i];
                    break;
                case "--show-whiteboard":
                    if (i + 1 < args.Length && int.TryParse(args[++i], out var showMs)) options.ShowWhiteboardMs = showMs;
                    break;
                case "--no-inject":
                    options.InjectHotkey = false;
                    break;
                case "--mute-hold":
                    if (i + 1 < args.Length && int.TryParse(args[++i], out var hold)) options.MuteHoldMs = hold;
                    break;
                case "--expand-duration":
                    if (i + 1 < args.Length && int.TryParse(args[++i], out var duration)) options.ExpandDurationMs = duration;
                    break;
                case "--log":
                    if (i + 1 < args.Length) options.LogPath = args[++i];
                    break;
                case "--config":
                    if (i + 1 < args.Length) options.ConfigFolder = args[++i];
                    break;
                case "--make-icon":
                    if (i + 1 < args.Length) options.IconPath = args[++i];
                    break;
                case "--expand-after":
                    if (i + 1 < args.Length && int.TryParse(args[++i], out var expand)) options.ExpandAfterMs = expand;
                    break;
                case "--collapse-after":
                    if (i + 1 < args.Length && int.TryParse(args[++i], out var collapse)) options.CollapseAfterMs = collapse;
                    break;
            }
        }

        return options;
    }
}
