AL Fluid Continuity 0.1.40

Fluid continuity, surface adhesion and dynamic trails for Amanatsu Location.
Requires the game's BepInEx IL2CPP installation. AL Pregnancy is optional.

Installation

Close the game. Extract the release archive into the game directory, keeping
the BepInEx/plugins/AL_FluidContinuity folder structure. Replace the previous
DLL rather than installing a second copy. Restart the game.

Existing settings migrate automatically to the English groups. Batch limits
and the local brush amount and radius for leakage and arousal are retired.
Particle limits start at 201 game-emission particles and 81 leakage
particles per outlet.
A new installation, or resetting a setting, uses the included
default preset. The optional presets/local.al.fluidcontinuity.cfg file contains
the same values; installing the DLL does not overwrite your configuration.

Settings

01 General: plugin and native static-texture switches.
02 Persistence and evaporation: retention between H scenes and surface drying.
03 Game emission: native withdrawal and direct-emission amount, speed and life.
04 Residual leakage: timed vaginal and anal leakage, pregnancy integration
   and particle parameters.
05 Emission variation: launch direction and speed variation for normal H
   emissions and residual leakage. Camera pour keeps its original trajectory.
06 3D fluid: original-game appearance switch, transparency, attached thickness,
   attachment reach, floor settling and a separate settled-floor lifetime.
07 Surface trails: skin and clothing marks from ordinary droplets, and hair
   trail enable, width and opacity for ordinary droplets and camera pour.
08 Arousal and clothing wetness: arousal threshold and update interval,
   followed by the clothing wetness and transparency applied by leakage or arousal.
09 Diagnostics: detailed event logging.

Descriptions in the configuration manager explain units, dependencies and
whether changes affect existing fluid or only new emissions.

Changes in 0.1.40

- Add Use original game appearance for Normal particle fluid. On selects
  the original-game style from 0.1.35 mirror mode; off keeps the 0.1.39
  appearance, including its highlights. The default is off.
- The switch updates existing fluid immediately. Transparency remains
  adjustable in both styles. Camera-pour appearance is unchanged.
- Remove the highlight-strength and mirror-strength sliders from the menu.
  The former mirror switch is replaced by the appearance switch. Previous
  values remain in the configuration for compatibility; the 0.1.39 shader
  and its highlight rendering are retained.

Changes in 0.1.39

- Fix Normal particle fluid and its cast shadows disappearing in Direct3D 12.
  Both particle shader passes now match their vertex output layouts.

Changes in 0.1.38

- Normal particle fluid keeps white-body lighting, received shadows and
  adjustable light highlights with reflections on or off. Reflection strength
  controls the scene image independently; zero no longer disables highlights.
- Native particle render parameters no longer overwrite the liquid's shadow
  brightness. Shadows darken direct lighting while leaving the white base.
- Built from 0.1.35. Other fluid behavior and existing setting values are retained.

Changes in 0.1.35

- The Normal particle pool uses a pure white tint with mirror reflections off.
  The white base receives ordinary lighting and highlights.

Changes in 0.1.34

- The particle pool used by the game's Normal liquid setting has a mirror
  strength slider for scene color, distortion and shine.
- The same particle fluid has a brighter base when mirror reflections are
  off, especially on unlit faces.

Changes in 0.1.31

- Hair liquid marks reuse a triangle index for the current posed mesh.
  Hair contact batches also reuse collider and solver data. Dense camera pour
  contacts take less CPU time to project and paint.

Changes in 0.1.30

- Starting a massage or entering water clears that character's fluid textures
  and droplets on the body. The game signals water entry even when the outfit
  hides no pieces. Settled floor drops keep their own lifetime.
- Residual leakage limits are shared across characters by default, with a
  separate limit for each outlet. Disable ShareLimitAcrossCharacters in
  04 Residual leakage to give each character their own limits.

Changes in 0.1.29

- Camera-pour contacts on hair proxies go to the plugin's hair canvas. The
  game's skin and clothing projector receives actual skin and clothing contacts.

Changes in 0.1.28

- Ordinary droplet contacts add dynamic wet marks to skin, clothing and hair.
  Camera pour uses the game's skin and clothing marks and adds plugin trails
  where it touches hair.
- Residual leakage and arousal update the affected clothing's wetness and
  transparency. Residual droplets add dynamic wet marks when they make contact.

Changes in 0.1.27

- Settled floor fluid has its own lifetime, counted from the moment each
  droplet settles. Changing this setting also affects existing floor deposits.
- Game-emission, residual-leakage and floor lifetimes accept 0 for no timed
  expiry. Particle limits and the existing scene/time-period cleanup still apply.
- Quantity limits count individual live particles, including airborne,
  attached and settled fluid. Excess particles are removed oldest first;
  a partly retained emission is no longer discarded as a whole batch.
  Recycling particles does not refill an already completed emission.
- Ordinary highlight fluid now has directional shading and receives the
  scene main light's shadows. Highlights are suppressed in shadow. Shadow
  casting remains opaque at every fluid transparency setting. The optional
  mirror mode keeps its native scene-sampling appearance.

Pregnancy linkage uses the current character's residual fraction (0 to 1).
Leakage particle count is the native recipe count multiplied by the configured
fluid amount and that fraction, then rounded to a whole particle (minimum one
for a positive emission). Leakage chance is also multiplied by the fraction.
Zero residual produces no linked leakage.

Changes in 0.1.26

- Camera pour keeps its original launch direction, speed variation, particle
  shape and material while airborne. It no longer receives the plugin's
  emission randomization or joins the merged attachment display in flight.
- After surface contact, transferred droplets still use plugin adhesion,
  appearance and trails. Entering or leaving camera pour keeps existing
  effects active, with native static textures suppressed when disabled.
- Normal H emission, residual leakage and existing configuration values are
  unchanged. Camera-pour exceptions are explained in the settings.

Changes in 0.1.25

- Camera pour uses its existing native emitter with plugin adhesion and trails.
  Entering this mode no longer suspends
  plugin effects or restores unwanted static decals. Its native emission
  amount, speed and lifetime remain controlled by the game.
- Native static textures are cleared using their actual shader properties,
  including cached clothing materials. Hiding them does not redirect property
  IDs to a nonexistent shader property.
- With native static textures disabled, the normal-H contact scanner and
  direct static-stain path return before processing regions, levels or hit
  history. Existing records remain available. Contacts while disabled do not
  create new static-stain records. Dynamic fluid textures remain active.
- Settings have English labels, descriptions, ordering and task-based groups.
  Existing values migrate without resetting. The default preset was updated.
- Attached fluid thickness now accepts 1% to 100%; the preset remains 5%.

Runtime behavior

The plugin reuses the native physics for free droplets and native FluidFlow
textures for skin and clothing. Transferred droplets leave the native particle
simulation. The separate attachment display does not run native physics.
Normal H source meshers are disabled while their display is redirected.
Camera pour keeps its native mesher for airborne droplets; the attachment
display contains only the transferred droplets, without copying flight. Hair
trails add surface simulation where the game has no equivalent hair canvas.
Massage and water-gun effects remain controlled by the game. Fluid shadows
remain opaque independently of fluid transparency.

Building from source

Use the .NET SDK and the managed references from your own game installation:

  dotnet build AL_FluidContinuity.csproj -c Release -p:GameRoot="C:\Games\AmanatsuLocation"

Alternatively set AL_GAME_ROOT to the installation directory. The supplied
shader bundles are embedded during compilation. The shader scripts require
Python, UnityPy and the Windows Direct3D shader compiler when rebuilding them.

Game assemblies are supplied by your local installation and are not included
in this source package.
