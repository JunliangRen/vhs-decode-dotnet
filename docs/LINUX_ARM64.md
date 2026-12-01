# Linux ARM64 release package

The self-contained archive includes .NET and ASP.NET Core, SQLite, libsndfile,
and libsoxr. The system needs glibc and the regular .NET native dependencies,
including ICU, OpenSSL, libstdc++, Kerberos, and zlib. Native CI builds on
Ubuntu 22.04 and verifies the extracted archive in clean Linux environments.

Run `./decode vhs --pal input.s16 output`. A standard external Arm Performance
Libraries installation enables the `armpl-fast` VHS FFT by default. For a custom
installation, set `VHSDECODE_ARMPL_LIBRARY` to the absolute path of the serial
LP64 library `libarmpl_lp64.so`. Without a working installation, automatic
selection uses `exact`. Use `--dsp-backend exact` to force it.

File preview requires FFmpeg and FFprobe on PATH. Use
`./decode vhs --pal --preview-server input.s16` and open the localhost address
printed by the command.

Build on native ARM64 Linux with the pinned .NET SDK and the dependencies used
by the release workflow.

```sh
pwsh ./tools/build-linux-release.ps1 -RuntimeIdentifier linux-arm64
```

The builder writes the archive and SHA-256 file to `artifacts/release/`.
`BUILD-PROVENANCE.txt` records the source and build settings. `ELF-ABI.json`
lists the architecture audit, loader paths, and imported ABI versions.
