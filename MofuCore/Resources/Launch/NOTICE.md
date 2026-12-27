# Third-party notice — launch log4j2 configurations

`log4j2-1.7.xml` and `log4j2-1.12.xml` in this directory are adapted from HMCL
(<https://github.com/HMCL-dev/HMCL>), commit
`3d690064adae4a08cc3ab4131531eb19d71fc857`, files
`HMCLCore/src/main/resources/assets/game/log4j2-1.7.xml` and
`HMCLCore/src/main/resources/assets/game/log4j2-1.12.xml`.

HMCL is licensed under GNU GPL version 3. These two configuration files are
included as embedded launch resources and remain subject to GPLv3; see the HMCL
repository (`LICENSE`) for the full license text. The rest of MofuCore remains
under Apache-2.0 unless otherwise noted.

## HMCL Transformer Discovery Service 1.0

`HMCLTransformerDiscoveryService-1.0.jar` in this directory is built from
`minecraft/libraries/HMCLTransformerDiscoveryService/src/main/java/org/jackhuang/hmcl/HMCLTransformerDiscoveryService.java`
(SPDX: GPL-3.0-or-later WITH AdditionRef-HMCL) in the same HMCL source revision, against
`modlauncher-4.1.0.jar` with Java 8 bytecode compatibility. It is embedded and written to
`libraries/org/jackhuang/hmcl/transformer-discovery-service/1.0/` before launching Forge + OptiFine.
The embedded service remains subject to HMCL licensing; see the HMCL repository for the full
license and additional terms. The rest of MofuCore remains under Apache-2.0 unless otherwise noted.
