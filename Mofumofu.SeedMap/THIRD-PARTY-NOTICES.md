# Third-Party Notices

## Cubiomes

This project uses Cubiomes by Cubitect, pinned to revision `e61f90580cbdd883214a8054670dacae655e59c0`. Cubiomes provides Minecraft Java biome, structure, and random generation calculations. It retains its upstream MIT license and Cubitect copyright notice.

The pinned upstream sources are located in `native/cubiomes/upstream/`. The license, source information, and file hash manifest are located in `licenses/cubiomes/`.

`native/cubiomes/seedmap.c` and `seedmap.h` are the Native C ABI adapter written by RZeroF1 for this project. The adapter defines boundaries, parameters, and resource lifetimes and is covered by the project's MPL 2.0 license.

`native/cubiomes/terrain.c`, `terrain.h`, and `terrain_tables.h` are the project's MPL 2.0 terrain-height implementation and finite mathematical profiles, written by RZeroF1. They reuse Cubiomes random-number and noise initialization functions. Minecraft client JARs, mappings, Java code, templates, textures, and verification tools are not included in the package.

Mofumofu vendors the `0.2.2` source revision and adds the cross-platform native build scripts in `native/`. The managed and native calculation code is unchanged.
