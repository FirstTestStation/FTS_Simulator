# Creating a New Simulated Device with Claude

This guide explains how to add a new simulated part (a logic chip, latch, decoder,
shift register...) to FTS_SIMULATOR **without writing any C#**, and how to get Claude
to write the definition file for you.

---

## 1. Which kind of device do you need?

A `DutProfile` can contain `<Device type="..." name="...">` elements. The `type` decides
how the device is built:

| Type | Defined by | New part needs C#? |
|---|---|---|
| `VoltageSource` | built in | no - just list `<Output name="..." volts="..."/>` |
| `I2cSlave`, `SpiSlave`, `SerialDevice` | built in | no - configured with attributes and children in the profile |
| **any other name** (`MC14599B`, `74HC138`, `SN74ACT164`...) | **`DevicesTypes\<type>.xml`** | **no** - this guide |

So a new logic part is one XML file plus one `<Device>` line in a profile.

### What the generic engine can model

- Address-selected, 1-bit-per-address memories (latches, registers): MC14599B.
- Pure combinational decoders with no memory: 74HC138.
- Edge-triggered shift registers: SN74ACT164.

### What it cannot model

- General combinational logic (counters, ALUs, arbitrary gates).
- True high-impedance outputs (see `whenFalse` below).
- Memory wider than 64 bits.
- Analog behaviour of any kind.

If a part does not fit, tell Claude - it will say so instead of forcing it into the DSL.

---

## 2. Where the file goes

The file **name must match the `type`** used in the profile: `type="74HC138"` loads
`74HC138.xml`. It is searched in this order:

1. `DevicesTypes\` next to the DutProfile XML
2. `DevicesTypes\` next to the executable

> **Folder name:** the code looks for `DevicesTypes` (with an **s**). The header comments
> of the reference XML files say `DeviceTypes` - follow the code.

> **Caching:** each type is parsed once and cached for the lifetime of the app (a failed
> or missing file is cached too). After editing a type file, **restart the simulator**.

---

## 3. Anatomy of a device type file

```xml
<?xml version="1.0" encoding="utf-8"?>
<DeviceType>

  <!-- Pins: name, direction, level used when the pin is not wired -->
  <Pin name="A0"  dir="in"  tie="low"/>
  <Pin name="CE"  dir="in"  tie="high"/>
  <Pin name="Q0"  dir="out"/>
  <Pin name="VDD" dir="power"/>          <!-- wireable, not modelled -->

  <!-- Optional: internal state. Bit n = cell at address n. -->
  <Memory name="mem" bits="8"/>

  <!-- Optional: address pins, MOST significant first -->
  <AddressBus pins="A2,A1,A0"/>

  <!-- What each output pin reads back -->
  <Output pin="Q{n}" n="0..7" expr="mem[{n}]"/>

  <!-- What happens to the state; first matching row wins -->
  <Rule when="RESET" do="mem[*]=0"/>

</DeviceType>
```

### `<Pin>`

| Attribute | Values | Meaning |
|---|---|---|
| `name` | text | Pin name. The simulator node is `{deviceName}_{pin}`, e.g. `U1_A0`. |
| `dir` | `in`, `out`, `inout`, `power` | `power` pins can be wired but are ignored by the logic and by the "not wired" warning. |
| `tie` | `low` (default), `high` | Level assumed when the pin has no wire. Choose the level that puts the real part in its **safe/idle state** (e.g. an active-low enable ties `high` = disabled). |

### `<Memory>` and `<AddressBus>`

- `<Memory name="..." bits="N"/>` - one bit per address, up to 64. The name is what you
  write in `expr` and `do` (`mem`, `latches`...).
- `<AddressBus pins="A2,A1,A0"/>` - the first pin is the MSB. Required whenever you use
  `addr` anywhere.

### `<Output>` - what a pin reads

| Attribute | Meaning |
|---|---|
| `pin` | Output pin. `{n}` is replaced when `n` is given. |
| `n="0..7"` | Expands the element into one output per value (`Q0`..`Q7`); `{n}` is also replaced inside `expr`. |
| `expr` | What the pin returns (see below). |
| `when` | Optional gate. Level-only. If false, the output is **not** driven by the device. |
| `whenFalse` | Optional literal (`0`/`1`) returned when `when` is false. Without it, the pin falls back to the box's own value (this is the "Hi-Z" behaviour). |

`expr` forms:

| Form | Returns |
|---|---|
| `mem[addr]` | the cell selected by the address bus |
| `mem[N]` | a fixed cell (parallel outputs) |
| `addr==N` / `addr!=N` | pure address comparison (decoders, no memory needed) |

Anything else is unsupported and falls back to the box's own value.

### `<Rule>` - what changes the state

Rules are read top to bottom and **the first matching row wins**, like a datasheet
function table. Put the highest-priority row (asynchronous reset/clear) first.

`when` is a `;`-separated list, all terms ANDed:

| Term | Meaning |
|---|---|
| `PIN` | pin is high |
| `!PIN` | pin is low |
| `PIN:rise` | pin went low -> high since the previous evaluation |
| `PIN:fall` | pin went high -> low since the previous evaluation |

(`:rise` / `:fall` work in `<Rule>` only, not in `<Output when>`. The very first
evaluation never reports an edge.)

`do` is a `;`-separated list of statements:

| Statement | Effect |
|---|---|
| `mem[*]=0` / `mem[*]=1` | clear / set every cell |
| `mem[addr]=PIN` | write the addressed cell from the pin's current level |
| `mem=shift(PIN)` or `mem=shift(A&B)` | shift left by one; new bit 0 = AND of the listed pins |

Any other statement is ignored and a warning is logged.

---

## 4. Using the device in a DutProfile

### Declare it

```xml
<Device type="74HC138" name="U5"/>
```

Override a pin's idle level on this instance with an attribute named after the pin
(`high`/`low`, `1`/`0`, `true`/`false`):

```xml
<Device type="74HC138" name="U5" E1="low" E2="low" E3="high"/>
```

### Wire it

Wire device nodes (`{name}_{pin}`) to **InterconnectIO digital port bits** (`PRn_m`), like
any other pin:

```xml
<!-- Inputs: driven by the box -->
<Wire from="PR0_0" to="U5_A0"/>
<Wire from="PR0_1" to="U5_A1"/>
<Wire from="PR0_2" to="U5_A2"/>

<!-- Outputs: read back by the box -->
<Wire from="U5_Y0" to="PR1_0"/>
```

Rules that matter when testing:

- An **input** pin is only driven by a port bit that is configured as **OUTPUT**
  (`DIGITAL:DIRECTION` = 1). A wired pin with nothing driving it reads **low**.
- An **output** pin is only visible through the port bit wired to it, and that bit must
  be configured as **input**. A bit configured as OUTPUT always reads back what the master
  wrote.
- A pin with **no wire** at all uses its tie level, and a warning is logged once
  (`... is not wired to a digital port bit - tied high/low`).
- A `<Fault>` that cuts a wire behaves like a broken cable: the device stops seeing that pin.

The device is evaluated at the start of every SCPI command and whenever a wired bit is
read, so a pulse spread over two `DIGITAL:OUT` commands is seen.

---

## 5. Working with Claude

### What to give Claude

1. **The datasheet essentials**: pin list with directions, and the function/truth table.
   A screenshot or pasted table is enough.
2. **The reference files** from this folder: `MC14599B.xml` (latch), `74HC138.xml`
   (decoder), `SN74ACT164.xml` (edge-triggered). They show every feature of the DSL.
3. **Which pins you will wire** to the box, so idle levels (`tie`) can be chosen well.

### Prompt template

```
Create a DevicesTypes XML for the <PART> for the FTS_SIMULATOR generic logic engine.

Datasheet:
<paste the pin list and the function table>

Follow the style of the attached reference files (MC14599B, 74HC138, SN74ACT164).
- Use only the supported DSL (Pin, Memory, AddressBus, Output, Rule).
- Tell me which behaviours of the part are NOT modelled.
- Choose each tie level so the part is in its safe/idle state when unwired, and say why.
- Put a header comment with the pin table and the truth table, in English.
- Then give me a <Device> line and a small Wire example for a DutProfile.
```

### What Claude should hand back

- The complete `<Type>.xml`, with an English header comment (pins, truth table, behaviour).
- A list of anything simplified (e.g. "Hi-Z modelled as a defined level").
- A ready-to-paste `<Device>` and `<Wire>` snippet.
- A few SCPI checks to prove it works (which bits to set, what to expect).

### Review checklist

Before accepting the file, check that:

- [ ] The file is named exactly like the `type`, and lives in `DevicesTypes\`.
- [ ] **Active-low pins** have the right `tie` (idle = inactive) and the `when` uses `!`.
- [ ] `AddressBus` lists pins **MSB first**.
- [ ] **Rule order** matches datasheet priority (asynchronous reset/clear first).
- [ ] Clocked parts use `PIN:rise` / `PIN:fall`; level-sensitive parts do not.
- [ ] Every pin that is used in `when`, `expr` or `do` is declared as a `<Pin>`.
- [ ] Every output has an `<Output>`; disabled outputs use `whenFalse` if the real part
      keeps driving a level.
- [ ] No unsupported statements (they are silently ignored apart from a log line).

### Verifying in the simulator

1. Copy the XML into `DevicesTypes\` and **restart** the simulator.
2. Add the `<Device>` and `<Wire>` lines to a DutProfile and load it.
3. Look for `[DutDevice]` messages in the console/log: unknown type, failed parse,
   unsupported action, or pins not wired.
4. Configure the driving bits as OUTPUT, set inputs with `DIGITAL:OUT`, and read the
   outputs with `DIGITAL:IN:PORTn:BITm?` (output bits configured as input).
5. Compare against the datasheet table, row by row. If a row fails, paste the SCPI
   sequence and the wrong result back to Claude - that is usually enough to fix it.

### If the part doesn't fit

Tell Claude what the part does that the DSL cannot express. The options are usually:

- **Simplify** the model to the behaviour your test plan actually exercises.
- **Split** the part into several smaller types.
- **Extend the engine** (a C# change in `DutViewModel_Devices.cs`): Claude can propose a
  new `expr`/`do` form, but this is only worth it if several parts will use it.

---

## 6. Worked examples in this folder

| File | Style | Shows |
|---|---|---|
| `MC14599B.xml` | level-sensitive latch | `Memory`, `AddressBus`, `Output when`, rule priority, `power` pins |
| `74HC138.xml` | combinational decoder | `addr!=N`, `whenFalse`, active-low enables |
| `SN74ACT164.xml` | edge-triggered shift register | `CLK:rise`, `mem=shift(A&B)`, asynchronous clear first |
