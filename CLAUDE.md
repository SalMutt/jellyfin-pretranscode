# Jellyfin Pre-Transcode Plugin

A Jellyfin plugin that detects when a user enters the credits portion of a TV episode and automatically begins transcoding the next episode in the background. When the user starts the next episode, the pre-transcoded segments are served instantly, eliminating buffering and startup delay. This creates a streaming-service-quality "next episode" experience for self-hosted Jellyfin servers.

## Architecture Overview

```
┌─────────────────────────────────────────────────────┐
│                   Jellyfin Server                    │
│                                                      │
│  ┌──────────────┐   ┌───────────────────────────┐   │
│  │ Playback     │──▶│ Credits Detection Service  │   │
│  │ Progress     │   │ (chapter markers / time %) │   │
│  │ Events       │   └───────────┬───────────────┘   │
│  └──────────────┘               │                    │
│                                 ▼                    │
│  ┌──────────────┐   ┌───────────────────────────┐   │
│  │ Next Episode │◀──│ Pre-Transcode Scheduler    │   │
│  │ Resolver     │   │ (queue + priority mgmt)    │   │
│  └──────┬───────┘   └───────────┬───────────────┘   │
│         │                       │                    │
│         ▼                       ▼                    │
│  ┌──────────────┐   ┌───────────────────────────┐   │
│  │ Device       │──▶│ FFmpeg Transcoding Worker  │   │
│  │ Profile      │   │ (background, low priority) │   │
│  │ Cache        │   └───────────┬───────────────┘   │
│  └──────────────┘               │                    │
│                                 ▼                    │
│                     ┌───────────────────────────┐   │
│                     │ Transcode Cache (disk)     │   │
│                     │ /cache/pretranscode/       │   │
│                     └───────────────────────────┘   │
└─────────────────────────────────────────────────────┘
```

### Key Components

- **PlaybackProgressHandler** - Listens to Jellyfin playback progress events to detect when a user reaches the credits region
- **CreditsDetectionService** - Determines credits start time using chapter markers, intro-skipper data, or a configurable percentage fallback
- **NextEpisodeResolver** - Resolves the next episode in a series given the current episode
- **PreTranscodeScheduler** - Manages the transcoding job queue, prevents resource contention with active streams
- **TranscodeWorker** - Wraps FFmpeg to transcode episodes using the client's device profile
- **TranscodeCacheManager** - Manages disk cache lifecycle (storage, eviction, size limits)
- **PlaybackDeliveryHandler** - Intercepts next-episode playback requests to serve pre-transcoded content

## Tech Stack

- **Language:** C# / .NET 9.0
- **Framework:** Jellyfin Plugin API (MediaBrowser.Controller, MediaBrowser.Model)
- **Transcoding:** FFmpeg (via Jellyfin's built-in MediaEncoder), with NVENC hardware encoding support
- **Build:** dotnet CLI / MSBuild
- **Target:** Jellyfin Server 10.11+

## Code Style

- Follow Jellyfin's existing code conventions (Microsoft C# style)
- Use `PascalCase` for public members, `_camelCase` for private fields
- Prefer async/await for all I/O operations
- Use dependency injection via Jellyfin's service container
- XML doc comments on all public APIs
- Nullable reference types enabled (`<Nullable>enable</Nullable>`)
- No `var` for non-obvious types; use explicit types for clarity

## Build & Run

```bash
# Build the plugin
dotnet build

# Build release DLL
dotnet publish -c Release

# Install: copy DLL to Jellyfin plugin directory
cp bin/Release/net9.0/publish/Jellyfin.Plugin.PreTranscode.dll \
   /path/to/jellyfin/data/plugins/PreTranscode/

# Restart Jellyfin to load the plugin
```

## Project Structure

```
Jellyfin.Plugin.PreTranscode/
├── Plugin.cs                          # Plugin entry point & registration
├── PluginServiceRegistrator.cs        # DI container service registration
├── Configuration/
│   ├── PluginConfiguration.cs         # User-configurable settings
│   ├── configPage.html                # Web UI config page
│   └── PreTranscode.js                # Config page controller script
├── Services/
│   ├── PlaybackProgressHandler.cs     # Playback event listener & credits trigger
│   ├── PlaybackDeliveryHandler.cs     # Cache lifecycle on playback start/stop
│   ├── PreTranscodeMediaSourceProvider.cs  # Direct-play source injection
│   ├── CreditsDetectionService.cs     # Credits timing detection
│   ├── NextEpisodeResolver.cs         # Series episode ordering
│   ├── PreTranscodeScheduler.cs       # Job queue management
│   ├── TranscodeWorker.cs             # FFmpeg transcoding wrapper (NVENC + software)
│   └── TranscodeCacheManager.cs       # Disk cache management & LRU eviction
├── Api/
│   └── PreTranscodeController.cs      # REST API for status/control
└── Jellyfin.Plugin.PreTranscode.csproj

Jellyfin.Plugin.PreTranscode.Tests/
├── CreditsDetectionServiceTests.cs
├── NextEpisodeResolverTests.cs
├── TranscodeCacheManagerTests.cs
├── TranscodeWorkerTests.cs
├── PreTranscodeMediaSourceProviderTests.cs
├── PlaybackDeliveryHandlerTests.cs
├── TestHelper.cs                      # Shared test utilities
└── Jellyfin.Plugin.PreTranscode.Tests.csproj
```
