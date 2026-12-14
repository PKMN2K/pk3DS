# ORAS Model Editor

This fork of [kwsch/pk3DS](https://github.com/kwsch/pk3DS) works with Pokémon Omega Ruby and Alpha Sapphire. The built-in 3D preview uses CPU rendering and runs without Ohana or a dedicated graphics card. No commercial model archive or game dump is included.

## Try the sample

Choose **Tools → Try the 3D owlet sample**. This opens a one-species test archive. Rotate the owlet, switch from Normal to Shiny, or choose **Replace PNG** on the Body texture and select `Samples/Sunset.png` for a red and gold recolor. Press **Play** below the model. Open **Animation** to choose a glance, bow or hop in the battle set. Try **Open motion file** with `Samples/Owlet.bch` for two more original test clips. The sample contains no Personal data. Its exported archive is for testing the editor only. Never install it over game data.

## First use

1. Extract the Windows x64 build into a writable folder. Launch **pk3DS.WinForms.exe**.
2. For a full project, open the folder containing the extracted RomFS and ExeFS in pk3DS. Choose **Tools → ORAS Model Editor**. With no project loaded, that command opens a file picker for an ORAS model archive, normally the file named **8** at `romfs/a/0/0/8`. Standalone archives use Pokédex numbers.
3. Select a species, its visual variant and a texture set. The variant list follows the model archive. Cosmetic variants and alternate stat records can differ. Check the preview before making a change.
4. Drag to rotate, right-drag to pan, and scroll to zoom. Hold Shift for finer zoom. Double-click or press Home to reset. Arrow keys and +/− also control the view. Use **Wireframe** to inspect triangles.

## Play an animation

1. Choose **Animation**. The editor initially loads the battle set for the selected model. Switch the source to Amie, movement or lip animations to look for other clips. Some slots are empty or hold auxiliary tracks. Numbered Game Freak clip names preserve the original zero-based slots, including gaps.
2. Press **Play** under the viewport, or press Space while the viewport has focus. Drag the timeline to pause and seek. The two frame buttons step in either direction. **Stop** restores the bind pose. Changing the texture palette keeps the current frame.
3. Use **Loop** and choose a speed between 0.25× and 2×. The player advances at 30 source frames per second at 1× and uses elapsed time to compensate for slower rendering. **Fit motion** samples the clip once to keep the camera steady for larger movements. You can still zoom and orbit.
4. **Open motion file** previews external motion packs or a skeletal BCH on the selected model. The track count shows how many bone names match. Partial matches can produce incomplete poses. Changing species or model clears the external preview.

The native player reads Game Freak Gen VI motion packs, skeletal BCH 0x21 curves and compatible Gen VII motions. It handles rigid and weighted vertices and recognized mesh visibility tracks. Motion packs may contain multiple kinds of data. Material, facial texture and effects animations and game-specific IK are outside this player. Playback does not edit animation data or convert motion formats. The BCH tab works only on embedded BCH sections, so some playable packs have no editable sections.

## Change a texture or model

- **Textures** shows the selected texture, dimensions, encoding and mip levels. Export a PNG, edit it, then use **Replace PNG** with the original dimensions. Replacements keep the texture format and regenerate lower mip levels. ETC1 and ETC1A4 color compression is lossy. Shared storage and unsupported mip layouts are read-only.
- **BCH files** lists model, normal, shiny, extra maps and motion resources. Select the member and section, then export or replace an uncompressed BCH. Use files made for the same ORAS compatibility version. The editor checks the resource class and structure. It cannot establish that a new skeleton, material layout or motion will work in-game.
- **Meshes** controls the separate shadow pass and extended attack vines for models with those named parts. Both start hidden in the bind pose. Mesh visibility tracks can reveal the vines during playback. These switches only affect the preview and the geometry in OBJ exports. The original parts stay in the archive.
- **Extra maps** can contain grayscale texture IDs. The preview matches ID maps by name and shows their raw values, which can be very dark.
- **Export OBJ** saves the visible bind-pose triangles and original UV coordinates before material transforms for inspection in Blender. Textures export separately. OBJ does not carry the rig or animations and cannot be imported here. Use an ORAS-compatible BCH for model replacement.
- **Ohana** can write a combined `.pc` file or start your installed [Ohana3DS Rebirth](https://github.com/gdkchan/Ohana3DS-Rebirth) executable. Choose the model with its current texture set and optionally one animation set. The chosen executable is remembered for the session. Playback depends on the animation and the external viewer. Changes in Ohana do not sync automatically. Import edited resources through **BCH files**.
- **Personal data** opens the existing pk3DS editor at the base species when a full project is loaded. Select the intended stat record there. The Personal editor can also open the model view. The two tools save separately.

## Export safely

Model edits are staged in memory across species. The **Edits** tab lists changed archive members. Reverting a member restores all its sections to their original state. **Export mod** writes a new `romfs/a/0/0/8` inside the chosen folder. It checks each edited member after rebuilding and refuses to overwrite an existing archive. Leave enough free space for a second archive. Close the window only after exporting. A later export includes all currently staged changes. Open the exported file in standalone mode to resume editing it.

The existing Personal editor writes game data to your loaded project when you close it. Keep a backup of that project. The new mod export contains the model archive only. To combine both sets of changes, place the exported archive in a separate working copy of the edited project at the matching RomFS path. Check the result in an emulator or on hardware before distributing a patch.

## Scope and development

The built-in viewport renders the bind pose or a sampled animation with indexed triangles, UV0 and a diffuse texture per mesh. It applies material UV transforms, sampler wrapping and a two-texture eye mask where recognized. It approximates lighting and alpha cutouts. Game-specific shaders, procedural effects, rig editing, new species slots and automatic FBX conversion are outside this build. Flat model GARCs and BCH compatibility 0x21 are the intended formats. This is an experimental editor. Automated fixtures use original synthetic data.

Build with .NET 10 on Windows. Run from the repository root.

```powershell
dotnet run -c Release --project tests/Oras
dotnet run -c Release --project tests/OrasWindows -- Samples/Owlet.garc
dotnet publish pk3DS.WinForms -c Release -r win-x64 --self-contained true -o dist
Copy-Item LICENSE.md, ORAS.md dist
```

The first harness is cross-platform. It exercises GARC access, LZ11, nested packages, mesh and texture decoding, skinning, playback timing, visibility, rendering, replacement, export and reopening. The second runs the actual Windows form and checks playback controls against the original demo and saves screenshots. For cross-compiling, pass `-p:EnableWindowsTargeting=true` to the publish command.

## Credits

- [pk3DS](https://github.com/kwsch/pk3DS) by Kaphotics and contributors provides the editor, game data and archive utilities. This fork retains its [GPL license](LICENSE.md).
- [Ohana3DS Rebirth](https://github.com/gdkchan/Ohana3DS-Rebirth) by gdkchan and contributors informed the interaction design and the PICA200, BCH and Pokémon container handling. Relevant format references include PkmnContainer.cs, PC.cs, BCH.cs and OBCHTextureReplacer.cs. The viewer is an optional external application.
- [Pokémon Forme Insertion](https://github.com/DSModdingTools/Pokemon-Forme-Insertion) documents the ORAS species index and eight-member model layout.
- [SPICA](https://github.com/gdkchan/SPICA) provided an independent format reference and serializer for compatibility checks.
