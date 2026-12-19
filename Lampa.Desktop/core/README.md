# sing-box-lx core

Bundled Windows x64 core: **1.14.3-lx.23-custom**. Same source and Lampa compatibility extensions as the Android core shipped in Lampa 1.5.17.

Base tag: `v1.14.3-lx.23`, commit `20f89c2f4cb3f77acaf3daa063bd857a055a5259`.
Go: `1.26.8`; platform `windows/amd64`; CGO disabled. Desktop tags come from `Makefile.lx`, including `with_clash_api` and `with_trusttunnel`.

SHA-256 of `sing-box.exe`: `bf6cb7a34ea4cbf1e26ce2cd96957ad8066647be60cda955560b9684ce9864e2`.

To reproduce, recursively clone the base tag, apply `scripts/lampa-lx23.patch`, and run `scripts/build-custom-core.ps1` with `SourceDir`, `ToolchainRoot` and `OutputPath`. The toolchain root must contain `go1268/` and `gopath/`.

The custom active health checks, priority rechecks and XHTTP compatibility extensions are preserved. Legacy `passive_check` is accepted but ignored; existing selection modes are not changed automatically.

The application still ships `wintun.dll`. Routing SRS files are cached and refreshed by the core.