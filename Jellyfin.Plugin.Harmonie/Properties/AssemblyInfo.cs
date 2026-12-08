using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("Jellyfin.Plugin.Harmonie.Tests")]
#if DEBUG
// tools/RewindPreview, which builds the plugin in Debug.
[assembly: InternalsVisibleTo("RewindPreview")]
#endif
