# FFmpeg and third-party notices

WeChatMentions includes the unmodified FFmpeg runtime
`n8.1.3-41-ga8029b6528-20261127`, built by FFmpeg-Builds as
`win64-lgpl-shared-8.1`. The component is separately licensed under GNU LGPL
version 3. The full LGPL and incorporated GPL license texts are included here.
Other components retain their own license terms. The application's own license
does not replace or restrict these third-party licenses.

This software is based in part on the work of the Independent JPEG Group.
The IJG-derived source-file notices from the exact FFmpeg source are in `IJG`.
WeChatMentions makes no changes to those source files or to the distributed
FFmpeg executable and DLLs. The upstream versions of those files are preserved
in the accompanying exact source archive.

This software is based in part on the work of the FreeType Team.
The FreeType Project license and notices are included under
`third-party/25-freetype` and `third-party/50-freetype`.

`third-party` contains source-local license, copyright, author, patent, and
notice documents for every dependency source stage used in this build,
including vendored dependencies. The index records each original source path
and the preserved document hash. ffnvcodec header notices are extracted from
their leading copyright/permission blocks; the index marks those excerpts.
The set intentionally includes build/test-only notices carried by the upstream
source trees rather than removing them based on an unverified link analysis.

Additional rav1e crate notices are under `rav1e-crates`; Rust standard-library
crate notices are under `rust-stdlib-crates`. Their indexes map each notice to
its crate and source member. Compiler-runtime notices include
Rust's MIT/Apache licenses and GCC's GPL license with Runtime Library Exception.
These texts are included locally so binary users do not need the large source
archives to read notices.

The corresponding FFmpeg source, dependency sources, original build scripts,
patches and reconstruction index are provided alongside the application as
the `FFmpeg-n8.1.3-41-ga8029b6528-sources-*` release assets. Extract the core
archive and dependency archives into one directory and read its README.
The component can be modified or replaced with a compatible executable and
shared libraries. No restriction is imposed on reverse engineering it for
debugging such modifications. Reconstruction limitations, including the
historical Cargo build-tool update, are stated in the source-bundle README.

Upstream FFmpeg: https://ffmpeg.org/
Upstream build: https://github.com/FFmpeg-Builds/FFmpeg-Builds/releases/tag/autobuild-2026-11-27-12-42
Source and runtime hashes are recorded in the JSON manifests in this directory.
