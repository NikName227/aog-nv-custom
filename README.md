# AgOpenGPS — NV custom build 6.8.5.11

This branch holds the **NV custom build** of AgOpenGPS: one commit per release, built on the
official AgOpenGPS 6.8.5 (WinForms). The version reads `6.8.5.x` — the first three numbers are the
official AgOpenGPS base, the last one is the custom release number.

- **Download:** the compiled release (all programs in one folder) is attached to the latest
  [GitHub Release](../../releases/latest). Only the latest build is kept there.
- **Settings:** the assembly version stays 1.0.0.0, so an update keeps the existing settings.
- Most custom functions are off until they are switched on, so an existing setup behaves as before.

## What is added on top of AgOpenGPS 6.8.5

**Turns (U / K) and turn planning**
- U-turn driven by path curvature: curvature transitions from the measured steering speed, delay
  and acceleration (Teach in the calibration window), entry arc easing onto the new row.
- K-turn = U-turn with a reverse leg; pulled implement: reverse by hand, optional autosteer pause.
- Pulled implement: the extra run past the row is computed from the hitch geometry (U, K, approach).
- Self learning of the side offset per turn side, measured on the implement against the new row.
- Turn limit lines: automatic from the first AB line and the boundary, offset per line and implement.
- Field turn plan (Min U-turn): physical zones from the field shape, pass order optimizer,
  plan follows the coverage, AB line breaks as their own zones.
- Approach onto a pass after leaving the field (e.g. refilling): along the turn line, the entry
  always turns into the field.
- One rule "on the line" (half a working width + 0.5 m, within 45 deg): switching autosteer on or
  off never starts a turn or moves the guidance line; a pass is driven to its end. With a plan, a
  turn is dropped while the tractor is a full working width off the line.
- A pass counts as worked when more than half of it is covered, summed over all breaks.
- Without a plan: next pass picked on entering the row; plan buttons (skip worked, start from
  position); K-turn with an earlier reverse and a direction tone.
- Double-trailed (TBT) implements get no run past the row - set them up as a single trailed one.
- Simulator that behaves like a tractor (rear axle, steering delay / speed / acceleration).

**Maps, boundaries, AB lines**
- Map App: background maps (Bing / Google satellite / national orthophoto) captured for the field.
- Geoportal boundary: orthophoto + cadastral parcels, select parcels -> boundary.
- Shapefile import (ZIP / SHP) for new fields.
- Smart AB: AB lines and curves that snap to the boundary and parcel lines; measuring tool.
- HUD button for map + cadastral parcels.

**Orchards**
- Orchard rows recorded from the painted sections, tree editing, orchard AB lines and turn plan.

**Sensor fusion (Advanced Sensor Fusion window)**
- Cabin sway compensation in four levels (per vehicle).
- Roll correction checked against the raw antenna; TM171 IMU on the chassis over USB (roll, heading).

**Feature switches**
- Custom functions are enabled per installation through an encrypted configuration file.

**Tools** (`tools/`)
- `tools/WheelCalib/` — wheel calibration rig for the WAS auto-calibration: `ESP32/` firmware for a
  wheel-mounted IMU (BNO085 or TM171) and `Bridge/` (Python) that forwards the measured wheel angle to
  the AIO Teensy module. See `tools/WheelCalib/Bridge/README.md`.

---

*Below: the original AgOpenGPS README.*

# AgOpenGPS - Guidance software

# ⚠️ Project Status: Maintenance Mode

AgOpenGPS WinForms has reached its final development stage (April 2026).

- ❌ No new features
- ❌ No refactoring
- ✅ Bug fixes only

👉 Active development has moved to the Avalonia version.

---

![Maintenance Mode](https://img.shields.io/badge/status-maintenance%20mode-red?style=for-the-badge)

[![GitHub Release](https://img.shields.io/github/v/release/agopengps-official/AgOpenGPS)](https://github.com/agopengps-official/AgOpenGPS/releases/latest)
[![Translation status](https://hosted.weblate.org/widget/agopengps/language-badge.svg)](https://hosted.weblate.org/engage/agopengps/)

Ag Precision Mapping and Section Control Software

AgOpenGPS is 2 programs. AgIO is the communication hub to the outside world and AgOpenGPS is the 
application. You can run either and within each, you can run the other.

You only need to run AgOpenGPS if you are using the simulator.

The software reads NMEA strings for the purpose of recording and mapping position information 
for Agricultural use. Also it has up to 16 sections of Section Control that can have unique widths 
or up to 64 same width sections to control implements application of product preventing 
over-application.

Also ouputs Pure pursuit steer angles from reference line for AB line, AB Curve and Contour guidance. 
Auto Headland called UTurn on Curve and AB Line with loops for narrow equipment. 
Mapping as a background can also be added.

Included in this repository is an application, and source folders. 

See the PCB repo for PCB layouts, firmware for steering and rate control, machine control, GPS and simulator. 

## Installation

1. Download the [Most Stable AgOpenGPS Release](https://github.com/agopengps-official/AgOpenGPS/releases)
2. Unzip or extract the contents to a folder (folder accessible by user not the root of C:\\)
Even on your desktop
3. Run AgOpenGPS.exe

## Building

1. Clone this repository (e.g. use Visual Studio to do so)
2. Open the solution (`SourceCode/AgOpenGPS.sln`) in Visual Studio
3. Add your code and (re)build
4. Execute the following command in the root folder to get a single `AgOpenGPS` folder containing all the applications:
   ```sh
   dotnet publish SourceCode/AgOpenGPS.sln
   ```

## Contributing

The `master` branch contains the most stable version of AgOpenGPS, while the `develop` branch
is actively being worked on and may not be ready for production use.

In order to contribute to AgOpenGPS, follow these steps:

1. Checkout the `develop` branch
2. Create a new branch named after your feature
3. Make your changes and commit to this branch
4. Create a PR targeting the `develop` branch

## Translation

We use [Weblate](https://weblate.org) to manage translations for this project.

If you want to help translate AgOpenGPS, follow these steps:

1. Create (or log in to) your free account on [Weblate](https://hosted.weblate.org)
2. Go to the [AgOpenGPS Project on Weblate](https://hosted.weblate.org/engage/agopengps)
3. Select your language (or add a new one if it's missing)
4. Translate strings directly in the web interface

### Translation Status

[![Translation status](https://hosted.weblate.org/widget/agopengps/multi-auto.svg)](https://hosted.weblate.org/engage/agopengps/)

## Links

- [AgOpenGPS Documentation](https://docs.agopengps.com/)
- [AgOpenGPS Forum](https://discourse.agopengps.com/)
- [PCB and Firmware Repository](https://github.com/agopengps-official/Boards)
- [SK21 Rate Control Repository](https://github.com/agopengps-official/Rate_Control)

## License

If you distribute copies of such a program, whether
gratis or for a fee, you must pass on to the recipients the same
freedoms that you received.  You must make sure that they, too, receive
or can get the source code.  And you must show them these terms so they
know their rights as Outlined in the GPLv3 License.

THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS "AS IS" AND ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT LIMITED TO, THE IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE ARE DISCLAIMED.
IN NO EVENT SHALL <COPYRIGHT HOLDER> BE LIABLE FOR ANY DIRECT, INDIRECT, INCIDENTAL, SPECIAL, EXEMPLARY, OR CONSEQUENTIAL DAMAGES (INCLUDING, BUT NOT LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR SERVICES;
LOSS OF USE, DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER CAUSED AND ON ANY THEORY OF LIABILITY, WHETHER IN CONTRACT, STRICT LIABILITY, OR TORT (INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE OF THIS SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.
