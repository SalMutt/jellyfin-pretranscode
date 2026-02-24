# PRD: Jellyfin Pre-Transcode Plugin

## Goal

Build a Jellyfin plugin that monitors playback progress and automatically pre-transcodes the next episode when a user reaches the credits of the current episode. Pre-transcoded content is cached on disk and served instantly when the user starts the next episode, delivering a seamless binge-watching experience without startup buffering delays.

---

## Phase 1: Plugin Skeleton & Configuration

- [x] Scaffold the .NET 8 plugin project with Jellyfin plugin API references
- [x] Implement `Plugin.cs` entry point with GUID, name, version, and description
- [x] Create `PluginConfiguration.cs` with settings: enable/disable, credits threshold %, cache size limit, max concurrent jobs, cache directory path
- [x] Build `configPage.html` web UI for the plugin configuration page
- [x] Register all services in the DI container via `IPluginServiceRegistrator`
- [x] Verify plugin loads in Jellyfin and config page renders

## Phase 2: Playback Monitoring & Credits Detection

- [x] Implement `PlaybackProgressHandler` subscribing to `ISessionManager` playback progress events
- [x] Build `CreditsDetectionService` that determines credits start time from: chapter markers, intro-skipper plugin data (if available), or fallback percentage (default 90%)
- [x] Filter events to only trigger on TV episodes (not movies, music, etc.)
- [x] Debounce/deduplicate triggers so a single credits-entry fires only one pre-transcode request
- [x] Add logging for all detection events with session and episode context

## Phase 3: Next Episode Resolution

- [x] Implement `NextEpisodeResolver` using Jellyfin's library API to find the next episode by season/episode index
- [x] Handle edge cases: last episode in season (advance to next season), last episode in series (no-op), specials
- [x] Respect user's watch status — skip already-watched episodes if configured
- [x] Cache episode ordering per series to avoid repeated library queries

## Phase 4: Pre-Transcode Engine

- [x] Implement `PreTranscodeScheduler` with a priority queue for transcode jobs
- [x] Build `TranscodeWorker` that invokes FFmpeg via Jellyfin's `IMediaEncoder` interface
- [x] Capture the requesting client's device profile (codec, resolution, bitrate) to match transcode output
- [x] Transcode the first N minutes (configurable, default 5 min) of the next episode
- [x] Run transcoding at reduced CPU priority to avoid impacting active streams
- [x] Cancel in-progress jobs if the user stops watching or switches content

## Phase 5: Cache Management & Delivery

- [x] Implement `TranscodeCacheManager` with configurable max cache size (default 10 GB)
- [x] Store pre-transcoded segments with metadata (episode ID, device profile, timestamp)
- [x] Implement LRU eviction when cache exceeds size limit
- [x] Build `PlaybackDeliveryHandler` to intercept playback start requests and serve cached content
- [x] Seamlessly transition from cached pre-transcoded content to live transcoding after cached segments end
- [x] Clean up cache entries when episodes are deleted from the library

## Phase 6: API & Monitoring

- [x] Create `PreTranscodeController` REST API with endpoints: GET /status, GET /queue, DELETE /cache
- [x] Add dashboard widget or config page section showing active jobs, cache usage, and hit/miss stats
- [x] Emit structured logs for all major events (trigger, transcode start/complete, cache hit/miss)
- [x] Add health check endpoint for monitoring integrations

## Phase 7: Polish & Edge Cases

- [x] Handle multiple simultaneous users pre-transcoding different episodes
- [x] Graceful behavior when disk space is low (skip pre-transcoding, warn in logs)
- [x] Handle server restart: clean up orphaned cache entries and incomplete transcodes
- [x] Add unit tests for credits detection, episode resolution, and cache eviction logic
- [x] Test with various client types (web, mobile, TV apps) and device profiles
- [x] Write user-facing README with installation and configuration instructions

---

## Success Criteria

- Plugin installs cleanly via Jellyfin's plugin system
- Credits detection triggers within 5 seconds of reaching credits
- Next episode starts playing within 2 seconds (vs. typical 5-15 second transcode startup)
- Background transcoding does not noticeably impact active stream quality
- Cache management keeps disk usage within configured limits
- Works across web, Android, iOS, and TV clients

---

<promise>PROJECT COMPLETE</promise> — Output this when all phases are done.
