# BillyBrio 🐮

**BillyBrio is [Brio](https://github.com/Etheirys/Brio) plus a bunch of extras for GPosers.** Everything regular Brio does, BillyBrio does too, and it follows every Brio update automatically.

## ✨ What BillyBrio adds

**BillyDrop: a one-click solid color backdrop**
- A solid color behind your characters, with your hair, tails and see-through clothes rendered exactly like the game draws them.
- At the top of the list (click it for settings), plus a color square next to Spawn: click to toggle, right-click to change the color.
- Exact, pixel-perfect color (great for cutting out in Photoshop), or a soft sky gradient.
- Leftover scenery, birds and effects are covered automatically; every actor's area fits its own skeleton, so long hair is kept whole.
- Hide the world, people, NPCs, mobs and minions; World light slider; Hue / Saturation / Light-Dark sliders.
- **Screenshot button** (next to Spawn): a **transparent background** PNG (hair strands and soft edges included, ready for Photoshop) or a super clean **normal screenshot**.
- Screenshots at 1080p, 1440p or 4K, optionally rendered at double size and shrunk, using the free [Custom Resolution](https://gitea.0x0a.de/0x0ade/DP-CustomResolution) plugin (optional). BillyBrio hides the HUD, waits for ReShade to catch up and freezes motion and physics for you.

**Cameras**
- New cameras start as a free cam, and any camera switches between Brio cam and free cam in one click.
- Face Camera: your actor looks at the camera (eyes, head, chest and waist, your pick).
- Lost an actor? Point any camera straight at them from the Camera Editor.
- The posing gizmo lines up in the ReShade Vertical Previewer.

**Faces and posing**
- Expression sliders in Face Control (from Ktisis), saved with your scenes.
- Bone locks saved with your scenes.

**Scenes and projects**
- Scenes load everyone back exactly where they were, with an option to load only what the scene has.
- Vanilla GPose settings are saved and restored with each scene, plus a reset-to-default button.
- Customize+ re-applies after loading, Clear Scene button, project location and preview pictures.
- Optionally hide the game's own windows in GPose, so only BillyBrio's windows are on screen.

**Spawning and the window**
- Spawn nearby overworld players from a searchable list, looking exactly as you see them (their own mods, effects, Glamourer and Customize+).
- Hide people and things in GPose, with checkboxes for players, NPCs, monsters, minions, objects and leftover props.
- Resize the main window by dragging its edges.

## 📥 Install

1. In game, type `/xlsettings` → **Experimental** → **Custom Plugin Repositories**.
2. Paste this link, tick **Enabled**, and click **Save**:
   ```
   https://raw.githubusercontent.com/billybelle-xiv/moo/main/billybrio/repo.json
   ```
3. Type `/xlplugins`, **disable regular Brio** (you can keep it installed), then search for **BillyBrio** and install it.

Your Brio settings, projects and presets are copied over the first time BillyBrio starts.
Only one of Brio or BillyBrio can be turned on at a time.

## 💛 Credits

BillyBrio is built on **Brio** by Minmoose, Asgard and the Brio contributors. All the core posing tools are theirs.
Please support them: [Ko-fi](https://ko-fi.com/minmoosexiv) · [Brio Discord](https://discord.gg/GCb4srgEaH).
Expression slider data comes from **Ktisis**. The HQ Bloom style of the background bloom is ported from **prod80**'s ReShade shaders (MIT). BillyBrio is licensed under GPL-3.0, like Brio.

Problems with BillyBrio's extras? Open an issue here, **not** on Brio's repo.
