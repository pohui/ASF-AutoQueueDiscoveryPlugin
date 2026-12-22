# AutoDiscoveryQueue (ArchiSteamFarm Plugin)

An ArchiSteamFarm (ASF) V7 plugin that automatically explores Steam discovery queues for every connected account when ASF launches.

## Features

- **Automatic on launch:** Runs once per ASF launch for each account after it logs on (ignores brief reconnects so it won't spam Steam).
- **Trimmer-safe for official ASF V7 builds:** Uses only ASF's own async file I/O (`File.ReadAllTextAsync` / `File.WriteAllTextAsync`), plain key/value config parsing, and `RandomNumberGenerator.Fill()` so it works cleanly inside trimmed single-file `ArchiSteamFarm.exe` releases.
- **Rate-limit friendly:** Adds a randomized startup delay per bot and uses ASF's built-in `ArchiWebHandler` session handling, automatic refresh, and rate limiter.
- **Manual commands (`Master` access):** Trigger queues on demand via ASF console or IPC.

## Installation (Pre-built Release)

1. Download `AutoDiscoveryQueue.dll` from Releases (or build from source below).
2. Create a folder at `plugins/AutoDiscoveryQueue/` inside your ArchiSteamFarm directory.
3. Place `AutoDiscoveryQueue.dll` inside `plugins/AutoDiscoveryQueue/`.
4. *(Optional)* Copy `AutoDiscoveryQueue.json.example` to `plugins/AutoDiscoveryQueue/AutoDiscoveryQueue.json` and customize it. If omitted, the plugin generates a default config on first load.
5. Restart ArchiSteamFarm.

When loaded successfully, you will see in `log.txt`:
```text
AutoDiscoveryQueuePlugin v1.0.0.0 loaded! Enabled=True, QueuesPerLaunch=3, StartupDelay=5-15s.
```

## Configuration (`AutoDiscoveryQueue.json`)

```json
{
  "Enabled": true,
  "QueuesPerLaunch": 3,
  "DelayMinSeconds": 5,
  "DelayMaxSeconds": 15,
  "AppDelayMilliseconds": 250
}
```

| Option | Default | Description |
| --- | --- | --- |
| `Enabled` | `true` | Enable or disable automatic discovery queue execution on launch. |
| `QueuesPerLaunch` | `3` | Number of discovery queues to clear per account on each ASF launch (`0` disables auto-run). |
| `DelayMinSeconds` | `5` | Minimum random delay before a bot starts its queue after login. |
| `DelayMaxSeconds` | `15` | Maximum random delay before a bot starts its queue after login. |
| `AppDelayMilliseconds` | `250` | Delay between clearing each app inside a queue. |

## Manual Commands

Requires `Master` access level:

| Command | Description |
| --- | --- |
| `EQ` / `EXPLOREQUEUE` | Run discovery queue for the current bot using the configured count. |
| `EQ <count>` | Run `<count>` queues (`1–10`) for the current bot. |
| `EQ all` | Run discovery queue for all connected bots. |
| `EQ <Bots> <count>` | Run `<count>` queues (`1–10`) for the specified bot(s). |

## Building from Source

### Requirements
- [.NET 11 SDK](https://dotnet.microsoft.com/download)
- [ArchiSteamFarm](https://github.com/JustArchiNET/ArchiSteamFarm) source matching your installed version (tested against `7.0.0.12`).

### Build Steps
1. Clone ArchiSteamFarm (matching your ASF version tag):
   ```bash
   git clone --depth 1 --branch 7.0.0.12 https://github.com/JustArchiNET/ArchiSteamFarm.git
   ```
2. Copy this repository's `AutoDiscoveryQueue/` folder into the cloned `ArchiSteamFarm/` root directory (next to `ArchiSteamFarm.csproj`).
3. Build the plugin in Release mode:
   ```bash
   dotnet build AutoDiscoveryQueue/AutoDiscoveryQueue.csproj -c Release -p:TreatWarningsAsErrors=false
   ```
4. Copy `AutoDiscoveryQueue/bin/Release/net11.0/AutoDiscoveryQueue.dll` into your ASF installation's `plugins/AutoDiscoveryQueue/` folder.

## Disclaimer

Use responsibly and at your own risk. Automated Steam store interactions may be affected by Steam rate limits or changes to Steam's endpoints. Limited Steam accounts generally do not receive seasonal sale trading cards from discovery queues.
