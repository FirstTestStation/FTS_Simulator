# FTS Simulator  800-1025-xxx

A Windows (WPF / .NET 8) **instrument rack simulator** for the FTS TestStation. It emulates
SCPI-driven bench instruments and the InterconnectIO box over **virtual serial ports**, so
OpenTAP test plans can be developed and debugged without any hardware.


## Purpose

The FTS Simulator has been developed to help beginners understand how a First Test Station (FTS) works in practice, without requiring any physical hardware. It also provides a way to evaluate the FTS concept before deciding whether to build or acquire a real test station.

The FTS Simulator can work with any software capable of sending SCPI commands over a serial port, such as Python. However, the examples provided with the simulator are designed to run with the OpenTAP sequencer, using the Keysight TAP Editor (with the free Community License) to develop test sequences that communicate with the simulated instruments.

Test stations are designed to test one or more products, which are connected to the station through various interfaces, such as cables or custom PCBs. In the FTS Simulator, multiple products can be simulated. These products are referred to as DUTs (Devices Under Test).

The FTS TestStation uses standard test instruments, including a digital multimeter (DMM), an arbitrary waveform generator (AWG), a programmable power supply (PSU), and an oscilloscope. To connect these instruments to the DUT, we designed the InterconnectIO Box. This box extends the capabilities of the instruments by providing practical resources such as relays, GPIOs, and communication interfaces, making it easy to connect to and test a DUT without requiring complex external electronics.

The InterconnectIO Box interfaces with the DUT through two standard 96-pin DIN 41612 connectors, providing a total of 192 pins. It offers a wide range of resources, and the included tutorials introduce the available hardware and demonstrate how to use it for self-testing the station and testing external devices.

Several tutorials are included, covering different DUTs and providing explicit electrical schematics. These examples demonstrate how to use the FTS for analog, digital, and communication testing.

Each simulated DUT is described using a simple XML netlist that defines the connections between instrument probes and DUT pins, the relays and relay banks used to route signals, and the faults that can be injected to simulate different test scenarios.

By completing the tutorials, users should gain a clear understanding of the FTS test station's capabilities and learn how to develop test sequences to control the instruments, interact with the DUT, and perform various tests.


<img src="Themes/simulator.png" alt="FTS Simulator main window" width="700">


## Getting started

### 1- Install FTS_Simulator

Run the installer `Installer\FTS_Simulator_Setup_x.x.x.exe`,

### 2- Install OpenTap

If not already installed, you will need to install the free OpenTAP.  Preference goes to Keysight package, with the Community License.

Keysight offers an automation package that includes OpenTAP, the Editor, and Connection Expert (instrument drivers). If you plan to communicate with SCPI instruments, it's recommended to install the latest [PathWave Test Automation package](https://www.keysight.com/gb/en/lib/software-detail/computer-software/pathwave-test-automation-2796935.html) instead of the standalone OpenTAP package. 


## 3- Required Plugins

The FTS test station and its associated instruments require several plugins to be installed. These plugins can be installed using the Keysight Package Manager (under **Tools** in the TAP Editor). Search for packages starting with "FTS". If none are visible (not already published), download the packages from GitHub using the links below:

- [FTS_AWG](https://github.com/FirstTestStation/FTS-OpenTAP-AWG-Plugin)
- [FTS_DMM](https://github.com/FirstTestStation/FTS-OpenTAP-DMM-Plugin)
- [FTS_PSU](https://github.com/FirstTestStation/FTS-OpenTAP-PSU-Plugin)
- [FTS_SCOPE](https://github.com/FirstTestStation/FTS-OpenTAP-SCOPE-Plugin)
- [FTS_InterconnectIOBox](https://github.com/FirstTestStation/FTS_InterconnectIOBox_OpenTAP_Plugin)

## 4- Install and configure Virtual Serial Ports

Download and install com0com to create the virtual serial ports used by the FTS_Simulator

com0com creates **pairs** of linked ports (a virtual null-modem cable). Whatever one side
writes, the other side reads.

- [com0com](https://sourceforge.net/projects/com0com/) 

Launch com0com setup by clicking Setup icon, configure Virtual ports according to the table below or the figure below:

| Instrument       | Serial Port IN | Virtual Port OUT|
|------------------|----------------|---------------- |
| InterconnectIO   | COM11          | COM21           |
| AWG              | COM12          | COM22           |
| PSU              | COM13          | COM23           |
| DMM              | COM14          | COM24           |
| SCOPE            | COM15          | COM25           |



<img src="Themes/com0com_Setup.png" alt="Virtual Ports Setup" width="400">

**Note:** Serial port number could be changed to any number but the change of number will require change on the xml file of the instrument on FTS_simulator

## 5- Configure Connection Expert


Launch Keysight Connection Expert and configure instruments using table below:

| Instrument       | Serial Port | Alias              
|------------------|-------------|--------------------|
| InterconnectIO   | COM11       | InterconnectIO_SIM |
| AWG              | COM12       | AWG_SIM            |
| PSU              | COM13       | PSU_SIM            |
| DMM              | COM14       | DMM_SIM            |
| SCOPE            | COM15       | SCOPE_SIM          |

** Note: **  Do not forget to set the Alias name, the Alias name are used on the OpenTAP sequence.


<img src="Themes/Con_Expert_Setup.png" alt="Instruments Setup" width="600">


## 6. Select DUT

The FTS_Simulator, like the true FTS_TestStation need to have DUT connected to the station before running the test sequence to validate if DUT is working properly. 

With FTS_Simulator, the DUT selection is done by selecting a DUT profile form a dropdown list. The DUT profile included with the FTS_Simulator has been designed to be a list of tutorials to help the test station comprehension.


Each tutorial is a **draw.io schematic** of a small DUT wired to the rack, a matching
**DUT profile** (netlist) and an **OpenTAP test plan**.

| # | Drawing | DUT profile | Test plan | Topic |
|---|---|---|---|---|
| 1 | `Tutorial1.drawio` | `DutInstruments_Only` | `Test_Intruments_Only` | instruments wired directly |
| 2 | `Tutorial2.drawio` | `DutInstruments_Relays` | `Test_Intruments_Relays` | instruments routed through relays |
| 3 | `Tutorial3.drawio` | `DutOpenCollectors` | `Test_OpenCollectors` | open-collector outputs through power relays, fault injection |
| 4 | `Tutorial4.drawio` | `DutOneRelayBank` | `Test_OneRelayBank` | one analog relay bank |
| 5 | `Tutorial5.drawio` | `DutDigital` | `Test_Digital` | GPIO / digital ports, logic latch |
| 5 | `Tutorial6.drawio` | `DutDigitalLatch` | `Test_DigitalLatch` | Test of device MC14599B (latch) |
| 6 | `Tutorial7.drawio` | `DutCommonRelayBank` | `Test_CommonRelayBank` | four chained relay banks feeding the DMM |
| 7 | `Tutorial8.drawio` | `DutCommunication` | `Test_Communication` | I2C / SPI / serial devices |


1. Start `FTS_Simulator.exe`.
2. Pick a DUT profile from the dropdown.
3. Check DUT Status to see if no error is declared

<img src="Themes/Dut_Setup.png" alt="DUT Profile Selection" width="700">

<br>
<br>

**Special additions**

Some DUT profiles have been added to help validate the instruments:

| # | DUT profile | Topic |
|---|---|---|
| A | `DutNone` | No DUT connected to the FTS Simulator |
| B | `DutDMM_Hi_Lo_Shorts` | DUT profile used to validate the DMM by simulating a short wire connected between the Hi and Lo inputs of the DMM |
| C | `ScopeProbeComp` | DUT profile used to validate the scope by simulating a probe connected to the scope's probe compensation test point |



## 7. Load DUT Setting

At this point, the DUT is connected to the test station and ready to be tested. Using test sequencer, we could run a sequence to test the DUT and validate if is working or not.

But before executing test sequence, we need to have openTAP sequencer to load the FTS_testStation instruments and DUts setting. In case of Tutorials, the required setting has been saved in FTS_simulator and could be imported in  OpenTAP Editor.

1. Start  OpenTAP `Editor.exe`.
2. Click on the **Instruments** on lower bar of the window to open the **Bench Settings** window
3. Click on icon **Import Settings profile** and select profile `Tutorial\TestSequence\FTS_SIM.TapSettings`
4. Verify of profile is loaded properly

<img src="Themes/Import_Setting.png" alt="DUT Setting" width="400">


## 8. Run Test Sequence

With Bench Settings loaded, we ready to select sequence and run sequence.

1. On Editor window, click on OPEN->File and select a TapPlan sequence located on directory `Tutorial\TestSequence\`.
2. Validate of the test sequence loaded match with the DUT profile selected (Use Tutorial table on step 4)
3. Run test sequence and watch the execution on the FTS_simulator.

**note:** Fault could be added to the DUT by clicking on the FAULT icon on the FTS_Simulator.


<img src="Themes/Test_Run.png" alt="Test Sequence" width="600">


## 7. SCPI Log

The bottom panel of the FTS_Simulator, **SCPI LOG**, shows all the SCPI traffic between the test station and the simulated instruments: the commands received and the responses sent. It is the first place to look when a test step fails or when an instrument does not answer as expected.

<img src="Themes/Simulator_log.png" alt="SCPI Log panel" width="700">

Each line has four columns:

| Column | Content |
|---|---|
| Time | Time of the exchange |
| Instrument | Instrument concerned (AWG, DMM, PSU, SCOPE, INTERCONNECTIO, DUT, ...) |
| Direction | Type of line (see the colors below) |
| Text | SCPI command, response or message |

| Color | Direction | Meaning |
|---|---|---|
| Amber | Received | Command received from the test station |
| Green | `TX` | Response sent by the simulator |
| Blue | `SYS` | Simulator message (profile in use, session log path, ...) |
| Red | `ERR` | Error (for example a COM port that cannot be opened) |

The panel scrolls automatically to the newest line.

### Buttons

| Button | Action |
|---|---|
| **Clear log** | Empties the SCPI LOG panel, **closes the current log file and starts a new one**. The previous file is kept in the `Logs` folder with everything recorded before the clear. |
| **Show log file** | Shows the current log file in Windows Explorer. |

### Log file

In addition to the panel, everything is saved to a text file, `FTS_Simulator-<date>_<time>.txt`, in the `Logs` folder next to `FTS_Simulator.exe`. The path of the current file is displayed in the panel when the log starts (`SIM  SYS  Session log: ...`).

A new file is created each time the simulator starts and each time **Clear log** is pressed. This is useful to isolate the traffic of one test run: press **Clear log** before running the test plan, then open the new file with **Show log file** to get only the exchanges of that run.

### Copy lines

Select one or several lines (Ctrl+click or Shift+click), then press **Ctrl+C**. The lines are copied to the clipboard as tab-separated text (Time, Instrument, Direction, Text), ready to be pasted into Excel or an email.




## 8. Instruments Selections

<img src="Themes/Instrument_Setup.png" alt="SCPI Log panel" width="700">
<br>
<br>

The FTS Simulator support many instruments and instruments could be changed directly from the FTS Simulator Window.  By clicking on the type of instrument (yellow button with 2 arrows at the right), a window will popup and instrument could be changed. The change of the instruments will be effective by clicking on the Restart button, who will restart the FTS_Simulator.

All change is documented on a xml file named **SimulationSetup.xml**/

This XML file defines which instruments FTS_Simulator uses. It lists every instrument the simulator supports, and the `enabled` flag (`true` or `false`) sets whether an instrument is active in the simulator.

## SimulationSetup.xml

This XML file defines which instruments FTS_Simulator uses. It lists every instrument the simulator supports, and the `enabled` flag (`true` or `false`) sets whether an instrument is active in the simulator.

### Changing the instruments from FTS_Simulator

The instruments can be changed directly in the FTS_Simulator application, without editing the XML file:

1. In the panel of an instrument, select the model to simulate (for example the Rigol DP821 instead of the Keysight E3644A for the PSU).
2. FTS_Simulator saves the selection in `SimulationSetup.xml`: the selected model is set to `enabled="true"` and the other models of the same role to `enabled="false"`.
3. Several instruments can be changed in a row. The changes are applied together when you click **Restart simulator**.

At startup, the simulator checks `SimulationSetup.xml`, the enabled instrument profiles and the DUT profiles, and writes the findings (`CHECK` lines) to the SCPI log. At least one AWG must be enabled: otherwise a configuration error is displayed.

The file can still be edited by hand. The change is then applied at the next start of FTS_Simulator.

### Structure

- `<Dut name="…" />`: the device under test for the session (currently `Demo_board`).
- `<Instrument … />`: one entry per simulated instrument.

| Attribute | Meaning |
|---|---|
| `role` | Function of the instrument (AWG, DMM, PSU, Scope, InterconnectIO), matching the OpenTAP instrument type the driver targets |
| `model` | Must match the Setup name selected in OpenTAP → Instruments, so the driver and the simulator use the same SCPI dialect |
| `xmlProfile` | Profile file in `Instruments/` that defines the SCPI command table and the com0com port the instrument listens on (the port is deliberately not duplicated here) |
| `enabled` | `true` for the instrument that is live in the simulator, `false` to keep an alternative on record without deleting its entry |

### Current configuration


Current configuration:

| Role | Model | XML profile | Enabled |
|---|---|---|---|
| AWG | Keysight_33120A | `Keysight_33120A-Sim.xml` | yes |
| AWG | Tektronix_AFG1000 | `Tektronix_AFG1000-Sim.xml` | no |
| DMM | Fluke_8808A | `Fluke_8808A-Sim.xml` | yes |
| DMM | Keysight_34401A | `Keysight_34401A-Sim.xml` | no |
| PSU | Keysight_E3644A | `Keysight_E3644A-Sim.xml` | yes |
| PSU | Tektronix_PWS4205 | `Tektronix_PWS4205-Sim.xml` | no |
| PSU | Rigol_DP821 | `Rigol_DP821-Sim.xml` | no |
| Scope | Tektronix_TBS1052B | `Tektronix_TBS1052B-Sim.xml` | yes |
| Scope | Keysight_EDUX1052A | `Keysight_EDUX1052A-Sim.xml` | no |
| InterconnectIO | InterconnectIO_800-1010 | `InterconnectIO-Sim.xml` | yes |



## Additional Information

## Other Software

**draw.io**
- This software was used to create the tutorial schematics.
- The red dots on the schematics are the node names listed in `SignalMap.xml`.
- Claude AI was used to read the electrical schematics and create the XML netlists used as DUT profiles.

**Inno Setup**
- This software was used to create the installation package of the FTS Simulator.
- The installer script (`FTS_Simulator.iss`) reads the version from the application, so the installer always matches the version displayed in the FTS Simulator title.
- The installer checks that the .NET 8 Desktop Runtime is installed and offers to open the download page if it is missing.


## XML Configuration File

## SignalMap.xml

Pin-to-SCPI map for the **InterconnectIO 800-1010** board. It lists all 196 signals on connectors J1 and J2 (98 pins each) and says how each one is reached from the OpenTAP plugin.

Each `<Signal>` element has these attributes:

| Attribute | Meaning |
|---|---|
| `pinRef` | Connector pin (e.g. `J1.A11`, `J2.C3`) |
| `name` | Net name on the board |
| `kind` | Signal type (see below) |
| `address` | Channel, port or bit identifier used in SCPI commands |
| `get` / `set` | SCPI query and command for reading or driving the signal |
| `reverse` | Relay that selects differential or single-ended routing (relay channels only) |

Signal kinds:

- **RelayChannel**: 64 matrix relay channels, grouped in 4 banks of 8, each with an H and an L line.
- **RelayCom**: the common bus of each bank (H/L). Bank-wide differential or single-ended selection is done with `ROUTE:CLOSE:REV BANKn`.
- **RelayPwr**: low-power and high-power relay contacts (`LPR1`, `LPR2`, `HPR1`) and `SSR1`.
- **DigitalBit** and **Gpio**: digital I/O bits and RP2040 GPIO pins.
- **AnalogAdc** and **AnalogDac**: analog inputs and outputs.
- **OC**: open-collector outputs.
- **OneWire** and **PsuRail**: 1-Wire lines and supply rails.
- **Instrument**: direct wires to external instruments (DVM sense and current), used in DutProfile `routesTo`.
- **Debug**: JTAG, SPI, serial and other board communication lines. These are not DUT test points.
- **Static**: ground, test points and spare pins. These are not SCPI-addressable.



## Instrument profile files (`Instruments/*.xml`)

Each XML file in `Instruments/` describes one simulated instrument (for example `Fluke_8808A.xml` or `InterconnectIO_Sim.xml`). It defines the serial port the instrument listens on and the SCPI commands it answers. The simulator needs no instrument-specific code: to add or change an instrument, edit or create its profile and reference it from `SimulationSetup.xml` (`xmlProfile` attribute).

### Root element

The root element name differs between profiles (`<DmmSim>`, `<InstrumentSimulator>`, ...) and carries these attributes:

| Attribute | Meaning |
|---|---|
| `model` | Instrument model name (must match the `model` in `SimulationSetup.xml`) |
| `port` | com0com port the simulator listens on. The OpenTAP driver connects to the other end of the pair |
| `prompt` | Text sent back after each command (e.g. `=>` for the Fluke 8808A). Empty for standard SCPI behavior: a setter replies nothing, a query replies with one line |

### Child elements

| Element | Purpose |
|---|---|
| `<Protocol>` | Serial settings: `BaudRate`, `DataBits`, `Parity`, `StopBits`, `Handshake`, `NewLine`. Must match the real instrument (e.g. 9600 8N1 for the Fluke, 115200 8N1 for the InterconnectIO) |
| `<ResponseDelay>` | Optional simulated latency per command: `MaxMs` alone gives a fixed delay, `MinMs` + `MaxMs` a random one. Remove the element for instant responses |
| `<Pair>` | One fixed command/response entry (see below) |
| `<Pattern>` | A regex-based rule for addressable commands (see below) |

### `<Pair>`: fixed commands

| Attribute | Meaning |
|---|---|
| `command` | Command text received from the driver |
| `response` | Text returned. Empty means no reply. `{RAND}` returns a random value (used for DMM measurements) |
| `Query` | Query command whose answer is changed by this command (makes the simulated instrument stateful) |
| `QueryValue` | Value that `Query` returns afterwards. If omitted, the value sent with the command is stored |

Example: `ROUTE:CLOSE:PWR LPR1` sets what `ROUTE:STATE:PWR? LPR1` returns (`QueryValue="1"`), so the driver can write a relay and read it back.

### `<Pattern>`: addressable commands

Used when a command family has many addresses (GPIO, ports, relay channels), so one entry replaces one `<Pair>` per address.

| Attribute | Meaning |
|---|---|
| `name` | Name of the value group |
| `set` | Regex matching the write command; the captured groups are the address and the value |
| `get` | Regex matching the read command for the same address |
| `default` | Value returned if the address was never written |

The simulator remembers the last value written to each address and returns it on read.

### Creating a new profile

1. Copy an existing profile with a similar role.
2. Set `model`, `port` and `<Protocol>` to match the instrument and your com0com pair.
3. Replace the `<Pair>` entries with the instrument's SCPI commands.
4. Add an `<Instrument>` entry for it in `SimulationSetup.xml`.


## DUT profile files (`DutProfiles/*.xml`)

A DUT profile describes the simulated device under test (DUT) and how it is wired to the InterconnectIO board and the instruments. Examples: `DutDigital.xml`, `DutDigitalLatch.xml`, etc .. Each file models one test setup, so you can switch between DUTs without changing any code.

Signal names used in `<Wire>` entries are the net names from `SignalMap.xml` (e.g. `PR0_0`, `K1_LP_C1`, `PWR_5V`, `DVM_H`), plus instrument terminals (e.g. `AWG+`, `SCOPE_CH1+`) and DUT-side pins.

### Root element

`<DutProfile name="…">` contains all the elements below. Several profiles are generated from a draw.io schematic or a netlist (see the comment at the top of each file) and should be reviewed before use.

### Child elements

| Element | Purpose |
|---|---|
| `<Wire from="…" to="…"/>` | Connects two signals or pins. A signal can appear in several wires (e.g. one DUT net wired to both `PR0_x` and `PR1_x`) |
| `<Device …>` | A simulated component on the DUT (optional, see below). Its pins are addressed as `<name>_<pin>` in wires, e.g. `U5_A0` |
| `<Fault label="…" wireFrom="…" wireTo="…"/>` | A fault that can be injected on an existing wire, so you can check that a test sequence detects it |
| `<Connection dutLabel="…" signal="…"/>` | Gives a board signal a DUT-side label (e.g. `5V Power` for `PWR_5V`) |


### Devices

`<Device>` entries are the simulated components on the DUT. They are not part of the test station. A device has a `type`, a `name` (used as the pin prefix) and type-specific attributes. There are two kinds:

| Kind | Types | Where it is defined |
|---|---|---|
| Built-in devices | `VoltageSource`, `I2cSlave`, `SpiSlave`, `SerialDevice` | Coded inside FTS_Simulator (C#). Configured only through attributes and child elements in the DUT profile |
| Integrated circuits (ICs) | `MC14599B`, `74HC138`, `SN74ACT164`, ... | One XML file per IC in the `DevicesTypes` folder. No C# change is needed |

#### Built-in devices

| Type | Simulates | Pins (wire them as `<name>_<pin>`) | Attributes and child elements |
|---|---|---|---|
| `VoltageSource` | Fixed ideal voltage sources | One pin per `<Output>`, named by the XML | `<Output name="…" volts="…"/>` per source |
| `I2cSlave` | I2C slave | `SDA`, `SCL` | `address` (e.g. `0x50`), `response` (`invert` or `echo`), memory contents (see below) |
| `SpiSlave` | SPI slave | `SCLK`, `MOSI`, `MISO`, `CS` | `response` (`invert` or `echo`), memory contents (see below) |
| `SerialDevice` | Serial device | `TX`, `RX`, `RTS`, `CTS` | `echo` (reply with the received text when no rule matches), `cts` (`high` or `low`, level of the device's CTS line), `<Rule send="…" reply="…"/>` |

- `I2cSlave` and `SpiSlave` have an addressed memory. `<Memory default="…"/>` sets the value of every address, `<Fill from to value/>` fills a range, and `<Register key="…" value="…"/>` sets one address (a multi-byte key is the address bytes, MSB first).
- A bus device answers the InterconnectIO `COM:*` commands only while its pins are wired, through any chain of wires, to the board bus pins (`I2C_SDA`, `I2C_SCL`, `USPI0_CLK`, `USPI0_TX`, `USPI0_RX`, `USPI0_CS`, `SERIAL_TX`, `SERIAL_RX`, `SERIAL_RTS`, `SERIAL_CTS`). A wire cut by a `<Fault>` makes the device silent, like a broken cable.

#### ICs

An IC is used in a DUT profile like this:

```xml
<Device type="MC14599B" name="U5" ce="high" wr="high" wd="high" reset="low"/>
```

`type` is the file name in `DevicesTypes` (case-insensitive on Windows). An attribute named after a pin (`ce`, `wr`, ...) overrides that pin's `tie` level for this instance (`high`/`low`, `1`/`0`, `true`/`false`).

### Recipe: Creating a New DUT Profile

To create a new DUT profile, you need to create a new netlist. You can write the connections directly, or draw an electrical schematic and let an AI assistant (Claude) generate the netlist for you.

1. Launch [Draw.io](https://app.diagrams.net/) to create a new schematic.
2. Import the library `FTS.xml` into Draw.io to help build the schematic.
3. Create the schematic using the components from the library (see the tutorial examples).
4. When complete, submit it to AI Claude or other AI  and ask it to create a netlist similar to the one in the tutorial example.
5. Add a few `<Fault>` entries for the wires you want to break during tests.
6. Place the file in the DUT profiles folder.
7. Run FTS_Simulator and load the new DUT profile. Check the Status box to verify that it loaded properly.


## Device type files (`DevicesTypes/<Type>.xml`)

A device type file describes a logic IC that can be placed on a DUT, such as `MC14599B.xml` (8-bit addressable latch), `74HC138.xml` (3-to-8 decoder) or `SN74ACT164.xml` (8-bit shift register). The generic logic-device engine loads these files, so a new IC needs no C# change.

The engine looks for `DevicesTypes\<Type>.xml` first next to the DUT profile, then next to the .exe.

The engine models address-selected, bit-level devices: registers, latches, decoders and shift registers. It is not a general logic simulator.

### Elements

The root element is `<DeviceType>`.

| Element | Purpose |
|---|---|
| `<Pin name dir tie>` | Declares a pin. `dir` is `in`, `out` or `power`. `tie` is the level an unwired input takes (`low` or `high`). Choose it so the device is in its idle state when nothing is connected, e.g. `high` for an active-low enable. `power` pins (VDD, VSS) can be wired in the schematic but are not modelled |
| `<Memory name bits>` | Internal state: `bits` 1-bit cells (latches, shift register), at most 64. Not needed for purely combinational parts |
| `<AddressBus pins="…"/>` | Pins forming the address, listed MSB first (e.g. `A2,A1,A0`). Its value is available as `addr` in expressions |
| `<Output pin expr [when] [whenFalse] [n]>` | Defines what an output pin drives (see below) |
| `<Rule when do>` | Changes the memory when a condition is true (see below) |

### Outputs

`<Output>` entries give the level of an output pin. Supported `expr` forms:

| `expr` | Meaning |
|---|---|
| `mem[addr]` | The memory cell selected by the address bus |
| `mem[3]` | A fixed cell (parallel outputs) |
| `addr==N` or `addr!=N` | Address comparison (decoders, no memory) |

- `mem` stands for the name given in `<Memory name="…">` (e.g. `latches[addr]`).
- `n="0..7"` with `{n}` in `pin` and `expr` creates one output per index (`Q0..Q7`) from a single line.
- `when` is a condition under which the output is driven: pin names separated by `;`, with `!` for low. When it is false, the output returns `whenFalse` if given. Otherwise it returns the value of the port bit it is wired to (the nearest thing to high impedance in the simulator).
- `whenFalse` is a fixed level forced when `when` is false, for push-pull outputs that are never tri-stated (e.g. a decoder driving 1 while disabled).

### Rules

`<Rule when="…" do="…"/>` updates the memory:

- Rules are evaluated top to bottom and the first matching one wins, like the priority order in a datasheet truth table.
- `when` is a list of terms separated by `;`, all of which must be true. Use `PIN` (high), `!PIN` (low), `PIN:rise` or `PIN:fall`.
- Supported `do` statements (separated by `;`):

| `do` | Meaning |
|---|---|
| `mem[*]=0` or `mem[*]=1` | Clear or set every cell |
| `mem[addr]=PIN` | Write the addressed cell with the level of a pin |
| `mem=shift(A&B)` | Shift up by one bit and insert the AND of the listed pins as bit 0. In XML, `&` is written `&amp;` |

### The example devices

| File | Type | Behavior |
|---|---|---|
| `MC14599B.xml` | Addressable latch | Level-sensitive. `RESET` clears all cells, a write needs `CE`, `WR` and not `WD`. `DATA` is bidirectional and outputs the addressed cell only in read mode |
| `74HC138.xml` | Decoder | Purely combinational, no memory. The selected `Yn` goes low only when the enables (`E1`, `E2` active low, `E3` active high) are satisfied. Uses `whenFalse="1"` to keep every output high while disabled |
| `SN74ACT164.xml` | Shift register | Edge-triggered. `CLK:rise` shifts in `A AND B`. The asynchronous active-low `CLR` is listed first, so it has priority |

### Recipe: adding a new IC

1. **Choose the file name.** Save it as `DevicesTypes\<Type>.xml`. `<Type>` is the value you will use in `type="…"`.
2. **Declare the pins** with `<Pin>`: `in` for inputs, `out` for outputs, `power` for VDD/VSS. Set `tie` to the idle level of each input.
3. **Add state if the part has any:** `<Memory>` for the cells and `<AddressBus>` if the part has an address.
4. **Describe the outputs** with `<Output>`, using one of the three `expr` forms. Add `when` for conditional outputs and `whenFalse` for outputs that are never tri-stated.
5. **Describe the state changes** with `<Rule>`, in datasheet priority order.
6. **Use it in a DUT profile:**

```xml
<Device type="<Type>" name="U1"/>
<Wire from="PR0_0" to="U1_A0"/>
```

Restrictions to know:

- Device pins connect only to the InterconnectIO digital port bits (`PRn_m`). A pin wired to anything else, or left unwired, takes its `tie` level (a warning is logged).
- A pin wired to a port bit is read as that bit's level only if the master has set the bit as an output. Otherwise it reads low.
- Output pins must go to bits the master reads as inputs. If the master configures a bit as an output, its read-back is the written value, not the device's.
- Edges (`:rise`, `:fall`) are detected at the start of each SCPI command, and again when a bound pin is read. A clock needs one `DIGITAL:OUT` command per level change.
- Type files are cached when first loaded. After editing or adding a type file, restart the simulator.
- Problems (unknown type, unwired pin, parse error) are written to the console and the log file with the prefix `[DutDevice]`.

Example (untested): a D flip-flop with active-low clear, as `DevicesTypes\DFF.xml`:

```xml
<DeviceType>
  <Pin name="D"   dir="in"  tie="low"/>
  <Pin name="CLK" dir="in"  tie="low"/>
  <Pin name="CLR" dir="in"  tie="high"/>   <!-- active low: high = not clearing -->
  <Pin name="Q"   dir="out"/>
  <Memory name="mem" bits="1"/>
  <Output pin="Q" expr="mem[0]"/>
  <Rule when="!CLR"     do="mem[*]=0"/>
  <Rule when="CLK:rise" do="mem[addr]=D"/>  <!-- no AddressBus: addr is always 0 -->
</DeviceType>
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

- **.NET 9 SDK** — to build and publish the app.
  <https://dotnet.microsoft.com/download/dotnet/9.0>
- **Inno Setup 6** — to compile the installer script.
  <https://jrsoftware.org/isdl.php>

Both are one-time installs on the machine you build the installer on. The
**end user** installing FTS Simulator only needs the **.NET 9 Desktop
Runtime** (not the SDK) — the installer checks for this automatically (see
[How the installer works](#how-the-installer-works) below).

1. Change version on FTS_Simulator.csproj
2. Publish the app.  Use Visual studio publish or command line.
3. Using Inno_Setup GUI, Load `FTS_Simulator.iss` and  **Build > Compile** (or press `Ctrl+F9`). 
4. The installer is written to `Installer\FTS_Simulator_Setup_<version>.exe`.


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


## 🤝 How to Contribute

We welcome contributions from the community to make FTS_Simulator even better!

If you have suggestions or bug reports, or want to contribute code, please follow these steps:

1. **Fork** the repository.
2. Create a new feature branch (`git checkout -b feature/AmazingFeature`).
3. Commit your changes (`git commit -m "Add some AmazingFeature"`).
4. Push to the branch (`git push origin feature/AmazingFeature`).
5. Open a **Pull Request** explaining your changes.

We appreciate your effort and collaboration!

## 📄 License

This project is licensed under the **MIT License**.

See the `LICENSE` file for more details.

## 🙏 Acknowledgments

* Thanks to Keysight for the Community License of the Test Automation Editor