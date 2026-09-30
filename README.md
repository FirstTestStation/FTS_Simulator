# FTS Simulator

A Windows (WPF / .NET 8) **instrument rack simulator** for the FTS test station. It emulates
SCPI-driven bench instruments and the InterconnectIO box over **virtual serial ports**, so
OpenTAP test plans can be developed and debugged without any hardware.

A simulated **DUT** (device under test) is described by a plain XML netlist: which instrument
probes which pin, which relays/banks route what, and which faults can be injected.

```
OpenTAP test plan ──COM──►  com0com pair  ──COM──►  FTS Simulator ──► instrument panels + DUT netlist
   (your plugins)          (virtual cable)          (SCPI engine)     (relays, banks, faults, devices)
```

## Features

- **Simulated instruments**, each defined by an XML command set:
  Fluke 8808A and Keysight 34401A (DMM), Keysight 33120A (AWG), Keysight E3644A (PSU),
  Tektronix TBS1052B (scope), and the **InterconnectIO** box.
- **Virtual serial ports**: several instruments at once, each on its own port.
- **DUT netlist** (`DutProfiles\*.xml`): `<Wire>` connections, `<Fault>` injection and
  simulated `<Device>` parts living inside the DUT. Selected from a dropdown at runtime.
- **Live routing**: signals from PSU/AWG/voltage sources flow through relays and relay banks
  to the DMM, scope and ADC/digital readers, resolved at the moment of each read.
- **Relay banks and power relays** from `SignalMap.xml`, with reverse-relay indicators and
  the commands `ROUTE:CLOSE`, `ROUTE:OPEN`, `ROUTE:CLOSE:EXCLUSIVE`, `ROUTE:OPEN:ALL`,
  `ROUTE:CHANNEL:STATE?`, `ROUTE:BANK:STATE?` and the reverse-relay controls.
- **Simulated devices inside the DUT**: voltage sources, I2C / SPI / serial slaves, and
  generic logic parts (MC14599B, 74HC138, SN74ACT164...) defined by a small XML file, with no C#.
- **Realistic timing**: optional `<ResponseDelay MinMs=".." MaxMs=".."/>` per instrument adds
  a simulated SCPI response latency.
- **SCPI engine** with semicolon-separated compound commands and `<Pattern>` regex entries
  for parameterized commands.

## Requirements

- Windows (the project targets `net8.0-windows`, WPF)
- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) to build, or the .NET 8
  Desktop Runtime to run
- [com0com](https://sourceforge.net/projects/com0com/) to create the virtual serial ports
- [OpenTAP](https://opentap.io) with the FTS plugins to run the tutorial test plans

## Getting started

### 1. Install and build

Either run the installer `Installer\FTS_Simulator_Setup_1.0.0.exe`, or build from source:

```powershell
dotnet build FTS_Simulator.sln -c Release
```

The instrument, DUT profile and device type folders are copied next to the executable.

### 2. Create the virtual serial ports (com0com)

com0com creates **pairs** of linked ports (a virtual null-modem cable). Whatever one side
writes, the other side reads.

1. Install com0com and open its setup tool.
2. Add one pair per simulated instrument (for example `COM10 <-> COM11`).
3. Give each pair a name you will recognise; the simulator listens on one end and your
   OpenTAP instrument connects to the other end.

> TODO: list the exact port pairs used by the FTS setup, and which instrument uses which.

### 3. Configure the simulation

`Instruments\SimulationSetup.xml` declares which instruments are simulated and which port each
one listens on. Each instrument has its own command-set file in the same folder.

> TODO: document the exact elements and attributes of `SimulationSetup.xml`.

### 4. Run

1. Start `FTS_Simulator.exe`.
2. Pick a DUT profile from the dropdown.
3. Point your OpenTAP instruments at the matching COM ports (the other end of each pair).
4. Run a test plan from `Tutorial\TestSequence\` (see below).

## The tutorials

Each tutorial is a **draw.io schematic** of a small DUT wired to the rack, a matching
**DUT profile** (netlist) and an **OpenTAP test plan**.

| # | Drawing | DUT profile | Test plan | Topic |
|---|---|---|---|---|
| 1 | `Tutorial1.drawio` | `DutInstruments_Only` | `Test_Intruments_Only` | instruments wired directly |
| 2 | `Tutorial2.drawio` | `DutInstruments_Relays` | `Test_Intruments_Relays` | instruments routed through relays |
| 3 | `Tutorial3.drawio` | `DutOpenCollectors` | `Test_OpenCollectors` | open-collector outputs through power relays, fault injection |
| 4 | `Tutorial4.drawio` | `DutOneRelayBank` | `Test_OneRelayBank` | one analog relay bank |
| 5 / 5a | `Tutorial5.drawio`, `Tutorial5a.drawio` | `DutDigital`, `DutDigitalLatch` | `Test_Digital`, `Test_DigitalLatch` | GPIO / digital ports, logic latch |
| 6 | `Tutorial6.drawio` | `DutCommonRelayBank` | `Test_CommonRelayBank` | four chained relay banks feeding the DMM |
| 7 | `Tutorial7.drawio` | `DutCommunication` | `Test_Communication` | I2C / SPI / serial devices |
| 8 | `Tutorial8.drawio` | - | - | - |

> TODO: check this table against your files (rows 1, 2, 5a, 7 and 8 are inferred from file
> names and order), and add one line per tutorial.

Drawings are in `Tutorial\Drawing`, PDF exports in `Tutorial\Pdf`, test plans and OpenTAP
settings (`FTS_SIM.TapSettings`) in `Tutorial\TestSequence`.

## From drawing to netlist

DUT profiles are not written by hand. The workflow is:

1. **Draw** the DUT and its connections in draw.io (`Tutorial\Drawing\*.drawio`).
2. **Convert** the drawing to a DUT profile XML using an AI assistant. Generated files start
   with a comment such as `Generated from Tutorial6.drawio - review before use`.
3. **Review** the result. The conversion keeps the drawing as drawn, so a mistake in the
   schematic (for example two relay contacts wired to the same node) ends up in the netlist.
   The header comment of the generated file flags such cases.
4. **Copy** the XML to `DutProfiles\`, restart or reselect the profile, and run the test plan.

## DUT profile format

```xml
<DutProfile name="MyDut">

  <!-- Simulated parts living inside the DUT; each exposes named nodes -->
  <Device type="VoltageSource" name="VSRC">
    <Output name="VS1" volts="2.5"/>
  </Device>
  <Device type="74HC138" name="U5"/>

  <!-- Netlist: from/to are pins or device nodes -->
  <Wire from="B10_H" to="VS1"/>
  <Wire from="B4_COM_H" to="DVM_H"/>

  <!-- Toggleable faults that cut a wire (like a broken cable) -->
  <Fault label="Fault #1" wireFrom="B10_H" wireTo="VS1"/>

</DutProfile>
```

- `<Wire>`: a plain cable, direction-agnostic. Connections through relays and banks depend
  on their **live state** at the time of each read.
- `<Fault>`: a wire cut. A device whose bus wires are cut goes silent.
- `<Device>`: built-in `VoltageSource`, `I2cSlave`, `SpiSlave`, `SerialDevice`, or any logic
  part defined in `DevicesTypes\`.

To add a new logic part (a decoder, latch, shift register...), see
[`DutProfiles/DevicesTypes/Creating_New_Devices_With_Claude.md`](DutProfiles/DevicesTypes/Creating_New_Devices_With_Claude.md).

## Repository layout

```
FTS_Simulator.sln / .csproj     solution and project (net8.0-windows)
InstSimulator.cs                SCPI engine shared by all instruments
SimulationConfig.cs             reads Instruments\SimulationSetup.xml
SignalMap.xml / SignalMapLoader InterconnectIO signals, relays and banks
DutProfileLoader.cs             loads DUT profile XML
Instruments\                    one XML command set per instrument + SimulationSetup.xml
DutProfiles\                    DUT netlists
  DevicesTypes\                 generic logic-device definitions
Serial\SerialSimServer.cs       virtual serial port server
ViewModels\ Views\ MVVM\        WPF UI (one panel per instrument, DUT view)
Themes\                         rack theme and icon
Tutorial\                       draw.io drawings, PDFs, OpenTAP test plans
Installer\ FTS_Simulator.iss    Inno Setup script and built installer
```

## Troubleshooting

- **A measurement is wrong only from time to time**: make sure you run a build that includes the
  `ApplyWires` fix (wiring is re-applied in place), especially with `<ResponseDelay>` enabled.
- **A logic device does nothing after editing its XML**: device types are cached, so restart
  the simulator.
- **A pin reads low**: an input pin is only driven by a port bit configured as **output**;
  an unwired pin uses its tie level and logs a `[DutDevice]` warning.
- **No answer from an instrument**: check that the OpenTAP resource uses the *other* end of the
  com0com pair, and that the port matches `SimulationSetup.xml`.

## License

> TODO: add the license.


# FTS Simulator — Packaging Guide

This document explains how to build a distributable Windows installer for
FTS Simulator, from a clean checkout to a single `.exe` a user can run to
install the app.

There are two steps:

1. **Publish** the app with `dotnet publish` — produces the framework-dependent,
   win-x64 build (exe, DLLs, and the XML data folders it reads at startup).
2. **Package** that publish output into a Windows installer with **Inno Setup**
   (`FTS_Simulator.iss`) — produces `FTS_Simulator_Setup_<version>.exe`.

FTS Simulator is **not** distributed as an OpenTAP package. It is a
standalone WPF application; OpenTAP packaging only applies to plugins
installed through the OpenTAP package manager, which does not fit a
standalone GUI app like this one.

## Prerequisites

- **.NET 8 SDK** — to build and publish the app.
  <https://dotnet.microsoft.com/download/dotnet/8.0>
- **Inno Setup 6** — to compile the installer script.
  <https://jrsoftware.org/isdl.php>

Both are one-time installs on the machine you build the installer on. The
**end user** installing FTS Simulator only needs the **.NET 8 Desktop
Runtime** (not the SDK) — the installer checks for this automatically (see
[How the installer works](#how-the-installer-works) below).

## Step 1 — Publish the app

From the project root (`FTS_Simulator\`, next to `FTS_Simulator.csproj`):

```powershell
dotnet publish -c Release -r win-x64 --self-contained false
```

This produces `bin\Release\net8.0-windows\publish\`, containing:

- `FTS_Simulator.exe` — the native x64 launcher
- `FTS_Simulator.dll`, `.deps.json`, `.runtimeconfig.json`
- Every third-party DLL (NuGet dependencies)
- `Instruments\` — instrument profiles and `SimulationSetup.xml`
- `DutProfiles\` — DUT profiles, including `DutProfiles\DevicesTypes\` (the
  generic logic-device definitions: `MC14599B.xml`, `74HC138.xml`, etc.)
- `SignalMap.xml`

These folders are copied automatically by the `<None Update="...">` /
`<None Include="...">` rules in `FTS_Simulator.csproj` — you do not need to
copy anything by hand.

**Verify the build before packaging.** Confirm `FTS_Simulator.exe` exists in
that `publish\` folder and is genuinely x64:

```powershell
$bytes = [System.IO.File]::ReadAllBytes("$PWD\bin\Release\net8.0-windows\publish\FTS_Simulator.exe")
$peOffset = [BitConverter]::ToInt32($bytes, 0x3C)
"{0:X4}" -f [BitConverter]::ToUInt16($bytes, $peOffset + 4)
```

Expect `8664` (x64). `014C` would mean x86, `AA64` would mean ARM64.

## Step 2 — Build the installer with Inno Setup

`FTS_Simulator.iss` (kept next to `FTS_Simulator.csproj`) drives this step.
It reads everything from `bin\Release\net8.0-windows\publish\`, so **always
run Step 1 first** — the `.iss` script does not call `dotnet publish` itself.

### Option A — Inno Setup GUI

1. Open `FTS_Simulator.iss` in Inno Setup.
2. **Build > Compile** (or press `Ctrl+F9`).
3. The installer is written to `Installer\FTS_Simulator_Setup_<version>.exe`.

### Option B — command line

```powershell
& "C:\Program Files (x86)\Inno Setup 6\ISCC.exe" FTS_Simulator.iss
```

(Inno Setup itself installs as a 32-bit app by default, hence `Program Files
(x86)` here — that has no bearing on the FTS Simulator build, which is x64.)

## How the installer works

`FTS_Simulator.iss`:

- Installs everything from the `publish\` folder into
  `C:\Program Files\FTS Simulator\` (native 64-bit `Program Files`, not
  `(x86)` — enforced by `ArchitecturesInstallIn64BitMode=x64compatible`).
- Creates Start Menu shortcuts and an optional desktop icon.
- Registers a standard entry in "Add or Remove Programs" for uninstalling.
- Before installing, runs `dotnet --list-runtimes` and checks for
  `Microsoft.WindowsDesktop.App 8.`. If it is missing, it offers to open the
  .NET 8 Desktop Runtime download page — the app is framework-dependent
  (`SelfContained=false` in the csproj), so it needs that runtime already on
  the target machine.
- Supports English and French (Inno Setup's built-in wizard text; the app's
  own UI language is unrelated to this).

## Releasing a new version

Keep these three in sync when bumping the version:

1. `<Version>` in `FTS_Simulator.csproj`
2. `#define MyAppVersion "..."` in `FTS_Simulator.iss`
3. Re-run Step 1 and Step 2 in order — Inno Setup does not detect a stale
   `publish\` folder, so an old publish will silently ship an old build
   under the new installer name.

Do **not** change `AppId` in `FTS_Simulator.iss` between versions — it is
the GUID Windows uses to recognize "this is an upgrade of FTS Simulator",
not a fresh side-by-side install.

## Troubleshooting

**`ISCC.exe` reports missing files.** Almost always means Step 1 was
skipped, or `publish\` is stale. Re-run `dotnet publish` and check the
folder exists at `bin\Release\net8.0-windows\publish\` before compiling the
`.iss` again.

**App crashes on a freshly installed machine with no visible error.**
Usually the .NET 8 Desktop Runtime is missing and the installer's check
didn't catch it (e.g. a newer major version is installed that this script's
text match doesn't recognize). Ask the user to run
`dotnet --list-runtimes` and confirm a `Microsoft.WindowsDesktop.App 8.x`
entry is present.

**Installer offers `Program Files (x86)` instead of `Program Files`.**
Means `ArchitecturesInstallIn64BitMode=x64compatible` is missing or was
removed from the `[Setup]` section of `FTS_Simulator.iss` — check it's
still there before re-running Step 2.
