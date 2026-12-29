using System;
using System.Windows.Forms;

namespace MusicBeePlugin
{
    public partial class Plugin
    {
        private MusicBeeApiInterface mbApiInterface;
        private readonly PluginInfo about = new PluginInfo();
        private LyricsSyncerPanel _panel;

        public PluginInfo Initialise(IntPtr apiInterfacePtr)
        {
            mbApiInterface = new MusicBeeApiInterface();
            mbApiInterface.Initialise(apiInterfacePtr);

            about.PluginInfoVersion = PluginInfoVersion;
            about.Name = "Lyrics Syncer";
            about.Description = "Dockable synced lyrics editor with timeline scrubbing, tap-to-sync, intermediate timestamp distribution, offset shifting, and line looping.";
            about.Author = "Personal Plugin";
            about.TargetApplication = "Lyrics Syncer";
            about.Type = PluginType.PanelView;
            about.VersionMajor = 1;
            about.VersionMinor = 0;
            about.Revision = 0;
            about.MinInterfaceVersion = MinInterfaceVersion;
            about.MinApiRevision = MinApiRevision;
            about.ReceiveNotifications = ReceiveNotificationFlags.PlayerEvents;
            about.ConfigurationPanelHeight = 0;

            return about;
        }

        public bool Configure(IntPtr panelHandle)
        {
            return false;
        }

        public void SaveSettings()
        {
        }

        public void Close(PluginCloseReason reason)
        {
            _panel?.Dispose();
            _panel = null;
        }

        public void Uninstall()
        {
        }

        public int OnDockablePanelCreated(Control panel)
        {
            void Attach()
            {
                _panel = new LyricsSyncerPanel(mbApiInterface);
                panel.Controls.Clear();
                panel.Controls.Add(_panel);
            }

            if (panel.InvokeRequired)
            {
                panel.Invoke((Action)Attach);
            }
            else
            {
                Attach();
            }

            // Return -1 so MusicBee fills the available panel height.
            return -1;
        }

        public void ReceiveNotification(string sourceFileUrl, NotificationType type)
        {
            switch (type)
            {
                case NotificationType.TrackChanged:
                    _panel?.OnTrackChanged();
                    break;
                case NotificationType.NowPlayingLyricsReady:
                    _panel?.OnLyricsReady();
                    break;
            }
        }
    }
}
