# Jellyfin Pre-Transcode Plugin

A Jellyfin plugin that automatically pre-transcodes the next episode when you reach the credits, so it starts playing instantly with zero buffering delay.

## How It Works

1. **Credits Detection** — When you're watching a TV episode, the plugin monitors your playback position. It detects credits using chapter markers (if available) or a configurable time threshold (default: 90% of runtime).

2. **Next Episode Resolution** — Once credits are detected, the plugin finds the next episode in the series, handling season boundaries automatically.

3. **Background Transcoding** — The next episode is transcoded in the background using FFmpeg at below-normal CPU priority, so it doesn't impact your current stream.

4. **Instant Playback** — When you start the next episode, the pre-transcoded content is served from cache, eliminating the usual 5-15 second transcoding startup delay.

## Installation

### From Release

1. Download the latest `Jellyfin.Plugin.PreTranscode.dll` from the releases page
2. Create a directory: `<jellyfin-data>/plugins/PreTranscode/`
3. Copy the DLL into that directory
4. Restart Jellyfin

### From Source

```bash
# Clone the repository
git clone <repo-url>
cd jellyfin-plugins

# Build
dotnet build Jellyfin.Plugin.PreTranscode -c Release

# Copy to Jellyfin plugins directory
cp Jellyfin.Plugin.PreTranscode/bin/Release/net8.0/Jellyfin.Plugin.PreTranscode.dll \
   <jellyfin-data>/plugins/PreTranscode/

# Restart Jellyfin
```

## Configuration

After installation, go to **Dashboard > Plugins > Pre-Transcode** in the Jellyfin web UI.

| Setting | Default | Description |
|---------|---------|-------------|
| Enable Pre-Transcoding | On | Master toggle for the plugin |
| Credits Threshold (%) | 90 | Fallback percentage of runtime to trigger credits detection |
| Pre-Transcode Duration | 5 min | How many minutes of the next episode to pre-transcode |
| Max Concurrent Jobs | 1 | Maximum simultaneous background transcodes |
| Max Cache Size | 10 GB | Disk space limit for cached transcodes |
| Cache Directory | (auto) | Custom cache path (defaults to Jellyfin's cache folder) |
| Skip Watched Episodes | Off | Skip pre-transcoding episodes you've already watched |

## API Endpoints

The plugin exposes REST endpoints for monitoring and management:

| Endpoint | Method | Auth | Description |
|----------|--------|------|-------------|
| `/PreTranscode/Status` | GET | User | Active jobs, queue size, cache stats |
| `/PreTranscode/Queue` | GET | User | Detailed active and queued job list |
| `/PreTranscode/Health` | GET | User | Health check for monitoring |
| `/PreTranscode/Cache` | DELETE | Admin | Clear the entire cache |
| `/PreTranscode/Cache/{episodeId}` | DELETE | Admin | Remove a specific episode from cache |

## Requirements

- Jellyfin Server 10.9+
- .NET 8.0 runtime (included with Jellyfin)
- FFmpeg (included with Jellyfin)

## Building & Testing

```bash
# Build
dotnet build

# Run tests
dotnet test

# Publish release
dotnet publish Jellyfin.Plugin.PreTranscode -c Release
```

## License

This plugin is provided as-is. See LICENSE for details.
