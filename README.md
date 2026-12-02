# AL Fluid Continuity

AL Fluid Continuity extends the fluid effects in **AmanatsuLocation**. Droplets stay active after emission, and fluid can carry over between supported scenes.

## Features

- **Moving droplets and wet trails.** Fluid clings to skin, clothing, and hair as characters move, leaving wet trails along the path it takes.
- **Floor deposits.** Droplets can settle on the floor and fade on a separate timer. Surface drying and scene retention are also adjustable.
- **Camera pour.** Droplets use the game's original appearance in flight and produce surface effects on contact, including trails on hair.
- **Leakage and clothing wetness.** Adjust timed leakage, emission variation, and clothing wetness. The optional [AL Pregnancy](https://github.com/rock-1995/AL_Pregnancy.dll/releases/latest) integration scales leakage with each character's residual fluid.

## Installation

1. Install **BepInEx 6 IL2CPP** for AmanatsuLocation.
2. Close the game and extract the install ZIP from the [latest release](https://github.com/rock-1995/AL_FluidContinuity/releases/latest) into the game folder. The DLL goes in `BepInEx/plugins/AL_FluidContinuity/`. On upgrades, replace the previous DLL.
3. Restart the game. With **BepInEx Configuration Manager**, press **F1** and open **AL Fluid Continuity**.

## Appearance and settings

Open **06 3D fluid** and look for **Use original game appearance**. With the switch off, ordinary droplets use a white base with directional lighting, highlights, and scene shadows. Turn it on for the game's reflective look. Switching updates existing ordinary droplets immediately, and transparency works in both styles.

Other settings control emission amount and speed, attached fluid thickness, and trail width and opacity. See the [full guide](source/README.txt) for the settings reference and build instructions.
