# .NET 10.0 compatibility for Space Engineers

Provides some of the performance benefits of the newer .NET runtime without having to recompile the game.

This repository ships **two** plugins:
- [`ClientPlugin/`](ClientPlugin/) — for the Space Engineers **game client**, loaded by [Pulsar](https://github.com/SpaceGT/Pulsar).
- [`ServerPlugin/`](ServerPlugin/) — for the Space Engineers **Dedicated Server**, loaded by [Magnetar](https://github.com/CometWorks/magnetar).

Common patches, rewriters, and tools used by both plugin assemblies can be found in [`Shared/`](Shared/).

UI / audio / render-only patches are skipped on the server.

## Prerequisites

### Client

- [Space Engineers](https://store.steampowered.com/app/244850/Space_Engineers/)
- [.NET 10.0 Runtime or SDK](https://dotnet.microsoft.com/en-us/download/dotnet/10.0)
- [Pulsar](https://github.com/SpaceGT/Pulsar)

### Server

- Space Engineers Dedicated Server
- [.NET 10.0 Runtime or SDK](https://dotnet.microsoft.com/en-us/download/dotnet/10.0)
- [Magnetar](https://github.com/CometWorks/magnetar)

## How to use

- **Client**: run the `Interim.exe` binary of Pulsar.
- **Server**: run the `Interim.exe` binary of Magnetar.

### Experimental .NET 11 roll-forward

Both plugins still target `net10.0`. The .NET 11 compatibility patches are enabled only
when running on .NET 11 or later. To select .NET 11 with both runtimes installed, set
`DOTNET_ROLL_FORWARD=LatestMajor` before launching if .NET 11 is the newest installed runtime.

The loader must supply a Harmony build that supports CoreCLR 11. Harmony 2.4.2 rejects
that runtime before the game starts. Harmony 3.0.0-rc.11 has been used for compatibility
testing. This requirement also applies to the Harmony patches in the loader and other plugins.

## Development

Local build paths (`Bin64`, `DS64`, `Pulsar`, `Magnetar`) are empty in `Directory.Build.props`.
To override them, copy its first `PropertyGroup` into `Directory.Build.props.user` (git-ignored)
in the repo root, wrapped in a top-level `<Project>` element, and fill in your paths.

`Bin64` and `DS64` are auto-detected from Steam if left empty.

### Tests

`tests/string-hash-collision` checks the `MyStringHash` collision fix against the game's
`VRage.dll` without starting the game. On .NET 10 vanilla `MyStringHash.GetOrCompute` hangs
forever when a new string's hash belongs to another string (SE-1606). `vanilla` expects that hang
and `patched` expects the fix's `ArgumentException` instead:

```
dotnet run -c Release --project tests/string-hash-collision -- vanilla
dotnet run -c Release --project tests/string-hash-collision -- patched
```

`tests/mod-string-hash` checks that mods and PB scripts get the string hash codes of .NET
Framework 4.8 (SE-2178). It compiles a mod-like source with the game's Roslyn, the way the game
compiles mods, and compares `string.GetHashCode`, `StringComparer.Ordinal`/`OrdinalIgnoreCase` and
`EqualityComparer<string>.Default` with the .NET 4.8 values. `vanilla` skips the rewriter and
expects .NET 10's random values, `patched` expects the .NET 4.8 ones:

```
dotnet run -c Release --project tests/mod-string-hash -- vanilla
dotnet run -c Release --project tests/mod-string-hash -- patched
```

`tests/whitelist-parity` checks that the plugin's copy of the game's default script whitelist
(`MySpaceGameDefaultIlCheckerPatch`) still has every type and member the game's own
`AllowDefaultNamespaces` whitelists. A missing entry blocks mods on .NET 10 only, like `TypeCode`
did after 1.211 (DIS-0171). Run it after every game update, on a built plugin:

```
dotnet run -c Release --project tests/whitelist-parity -- <Bin64> ClientPlugin/bin/Release/net10.0/DotNetCompat.dll
dotnet run -c Release --project tests/whitelist-parity -- <DS64> ServerPlugin/bin/Release/net10.0/DotNetCompat.dll
```

`tests/net11-roll-forward` checks delegate invocation list enumeration, voxel-hand material
restoration and terminal debug labels against the installed game's methods. It also checks that the patches are
disabled on .NET 10. Set `Bin64` to the game binary directory. If both runtimes are installed
and no higher runtime is available:

```sh
DOTNET_ROLL_FORWARD=Major dotnet run -c Release --project tests/net11-roll-forward -p:Bin64="$Bin64" -- "$Bin64"
dotnet build -c Release tests/net11-roll-forward -p:Bin64="$Bin64" -p:HarmonyVersion=3.0.0-rc.11
DOTNET_ROLL_FORWARD=LatestMajor dotnet tests/net11-roll-forward/bin/Release/net10.0/Net11RollForwardTests.dll "$Bin64"
```

## Credits

- `SpaceGT` for his contribution in fixing a lot of issues with the .NET 10 port, especially mod support. 

## Bug reports

Please start a support thread on the [Pulsar Discord](https://discord.gg/z8ZczP2YZY)

## License

[AGPL v3 only](LICENSE) (`AGPL-3.0-only`).
Your own plugins can stay closed when they use the interfaces we document for
third-party use. See the [plugin exception](EXCEPTION.md) for details.
See the [licensing guide](LICENSING.md) for scope and source requirements.

[Alternative licensing](LICENSING.md#alternative-licensing) is available case by case.
