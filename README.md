# GTA V Haptics – GTA V Enhanced → SimHub bass shakers

Feel GTA V Enhanced (story mode) in your seat: gunfire, crashes, hits and explosions, plus the game's own rumble played live (engine, rough roads, curbs, landings), each with its own feel and its own shakers.
It works like the Starfield plugin: a small DLL in the game folder catches the controller rumble the game sends, and a SimHub plugin plays it on your bass shakers.

## How it gets the events
`GTA5_Enhanced.exe` imports `XINPUT1_4.dll` and sends controller rumble through `XInputSetState`. Our `XInput1_4.dll` in the game folder passes every call on to the real Windows DLL. It also shares the two motor levels with SimHub through shared memory (`Local\GTAVHaptics`). This approach:
- needs no ScriptHookV, so it doesn't break when Rockstar patches the game;
- uses the rumble Rockstar designed for every weapon, crash, explosion and road surface;
- works without a controller: when none is connected, the DLL reports an idle virtual one so the game still sends rumble (`FakeController=1`). The virtual pad never sends input, so keyboard and mouse prompts stay.

## Story mode only: BattlEye
GTA Online uses BattlEye, which doesn't allow extra DLLs in the game. Using this DLL with BattlEye on can block the game from starting or put your account at risk.
- To play story mode with haptics: in the Rockstar Games Launcher, open **Settings > Grand Theft Auto V Enhanced** and uncheck **Enable BattlEye**.
- For GTA Online, run **`Uninstall.bat`** first and turn BattlEye back on.

The plugin turns the rumble into four effects:

| Effect | From | Feel (default) | Shakers on the 10-shaker rig |
|---|---|---|---|
| Gunfire | sudden rise, light motor leads | punch, 55 Hz, 90 ms | front corners, seat bottom, seat back L/R, wheel deck |
| Crashes, hits and explosions | sudden rise, heavy motor leads | heavy punch, 30 Hz, 280 ms | rear corners, seat bottom, seat back L/R, pedals |
| Heavy rumble (engine, rough road, landings) | heavy motor, live | 28 Hz tone that follows the motor | all 4 corners, seat bottom, pedals |
| Light rumble (road texture, weapon buzz) | light motor, live | 48 Hz tone that follows the motor | seat bottom, seat back L/R, wheel deck |

## Plugin page in SimHub
- Each effect has an on/off switch, frequency, length (fade for the live layers), strength, feel (punch / surge / rumble) and a **Test** button. **Test all effects** plays them all in turn.
- The routing grid sets which shaker plays which effect. Each channel has a level and a Test button.
- Shakers are copied from ShakeIt Bass Shakers. You also get **Import from ShakeIt**, **Reset to default split**, **Add output**, **Move to this card** and **Remove**.
- **Reading the game's rumble**: **Ignore rumble below** filters out faint background rumble. **Gunfire when light motor is above** sets where gunfire ends and crashes begin. Live meters and a list of the last events help you tune by eye.
- SimHub properties for ShakeIt custom effects and dashboards: `GTAVHapticsPlugin.Pulse`, `.RumbleHeavy`, `.RumbleLight`, `.LastKind`, `.EventCount`, `.Count_shot`, `.Count_impact`, `.GameLinkActive`.

## Install
1. Close GTA V. Install the [.NET SDK](https://dotnet.microsoft.com/download) and the Visual Studio C++ build tools if they aren't on the PC.
2. Double-click **`BUILD-AND-INSTALL.bat`**. It builds both parts, then:
   - finds the game (Steam, Rockstar or Epic; asks otherwise) and SimHub;
   - copies `XInput1_4.dll` into the game folder, saving any other one that was there as `XInput1_4.dll.before-gtavhaptics`, and adds `GTAVHaptics.ini`;
   - installs `GTAVHaptics.dll` into SimHub.
3. (Re)start SimHub, enable **GTA V Haptics** if it asks, and press the Test buttons.
4. Turn BattlEye off (see above). Start story mode with **Vibration** on in **Settings > Controls**. **F8** in game sends one of each effect through the whole chain.

`dist\GTAVHaptics-local\Uninstall.bat` removes it and puts back any DLL that was there before.

## Settings in the game folder: `GTAVHaptics.ini`
```
FakeController=1       no controller connected: report an idle one, so the game still sends rumble
ForwardToController=1  a real controller still rumbles too
TestKey=119            in-game test key (119 = F8, 0 = off)
```
`GTAVHaptics.log` (game folder) records which DLL loaded, whether a virtual controller was reported, and the first rumble the game sent.

## Not tested in game yet
- **Does GTA V send rumble while you play on keyboard and mouse?** If the log never says *game sends rumble*, GTA may rumble only while a controller is the active input. Connecting a controller, or touching its stick once, fixes it.
- **The split between gunfire and crashes** depends on how Rockstar tuned each motor. Use the event list on the plugin page and the *Gunfire when light motor is above* slider.

## Build by hand
`dotnet build -c Release` in `plugin\`, `game\build.bat` for the DLL, or `make-release.ps1 -Version vX.Y` for the release zip in `dist\`. The project references the DLLs in `C:\Program Files (x86)\SimHub`; change `SimHubDir` in `plugin\GTAVHaptics.csproj` if yours is elsewhere.
