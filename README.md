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

**Clips and camera moves** *(early version, expect bugs)*
- Record your scene as an MP4 or a looping GIF, ReShade included: a living photo where only PixieDot, the lights and the camera move, or everyone in motion.
- Save only the moving PixieDot (see-through video or PNGs) to lay over an edited still.
- Camera moves (push in, slide, arc, full circle, dolly zoom, handheld, your own points) and lights that circle, swing or drive past.
- Stop time: one button freezes the whole world, and you can still fly the camera through it.

**PixieDot** (petals, snow, lanterns & more)
- 46 looks that sit in your scene, some behind your characters and some in front: snow, cherry blossoms, rose petals, dandelion seeds, glowing paper lanterns, rain, beach splash, fire sparks, electricity, smoke, floor fog, steam, butterflies, fireworks, falling money, spinning coins and more.
- Mud, frost or water right on your characters, in every pose, wet clothes included. A magic circle under them, or ice on the lens. All of it goes with any look.
- Sliders for how they look, how they move and where they come from. Save your own looks, and add your own coin pictures.
- Screenshots save them as separate transparent layers (in front and behind), ready for Photoshop.

**BillyBloom**
- Makes the bright parts of the background glow while your characters stay clean. Works together with ReShade.
- Light streaks: street lamps and headlights stretch into long lines, like a rainy night through glass.

**Colorways**
- A sleeker look with eight colorways: Midnight, Sakura, Lavender, Ocean, Matcha, Peach, Noir and Strawberry Milk.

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

### 🧪 Test builds

Want new things before everyone else? In `/xlsettings` → **Experimental**, turn on **Get plugin testing builds**. Then open BillyBrio in `/xlplugins` and tick **Receive plugin testing versions**.

## 💛 Credits

BillyBrio is built on **Brio** by Minmoose, Asgard and the Brio contributors. All the core posing tools are theirs.
Please support them: [Ko-fi](https://ko-fi.com/minmoosexiv) · [Brio Discord](https://discord.gg/GCb4srgEaH).
Expression slider data comes from **Ktisis**, and so does the way Yoink asks the game for someone (GPL-3.0). The moving faces come from **Slappy & Grabby** by CandyApple ([source](https://github.com/CandyAppleUwU/SlappyGrabby), GPL-3.0). The HQ Bloom style of BillyBloom is ported from **prod80**'s ReShade shaders (MIT). BillyBrio is licensed under GPL-3.0, like Brio.

Problems or ideas? Click the **(i)** at the top of BillyBrio's main window, then **Report a problem** or **Suggest something**. No account needed. BillyBrio is made by one person in their spare time, so fixes and ideas happen when they can. You can also open an issue here, but please **not** on Brio's repo.
