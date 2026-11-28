# Additional Rust source and attribution materials

These materials accompany the unmodified FFmpeg runtime used by WechatMentions
0.4.0. They supplement the dependency source archives from upstream build run
45996323650. They do not claim a byte-for-byte reproduction of that runtime.

## rav1e source dependencies

The rav1e source revision is `31435de9d76fddd38f6dcc31d4014574cebb2092`.
`Cargo.lock` is the original lockfile at that revision, not a recovered post-build
lockfile. Its SHA-256 is
`4dc33950691aaf914acc9fd06b533170b73f93b3de5c0bb9abe48a7ed9276401`.
The lockfile in the same-run dependency source archive is byte-identical.

`crates/` contains all 273 registry packages from that original lockfile, including
optional, development, and other-target packages. Every archive was downloaded
from the official crates.io distribution service and verified against its
lockfile checksum. `CRATE-SOURCE-MANIFEST.json` records each source URL, length,
and SHA-256. Their total compressed length is 46,821,625 bytes. The two local
workspace packages, rav1e and ivf, are in the separately supplied rav1e source
archive. This collection intentionally includes more packages than the Windows
runtime links.

The upstream build script runs `cargo update cc` before `cargo cinstall`.
The same-run variant log records that build stage as cached, so it does not
identify the post-update cc version. Cargo's documented conservative update
keeps unrelated locked packages. All cc versions available during this audit
from 1.2.26 through 1.12.0 require jobserver and libc versions compatible with
the original lock's jobserver 0.1.33 and libc 0.2.172. Other possible changes
are shlex and find-msvc-tools, which have no non-development dependencies and
belong to the host cc build-tool chain. cc itself is declared as a build
dependency. This leaves no identified change to rav1e's linked Rust library
source versions. Twelve crate/version source paths embedded in the distributed
avcodec DLL independently agree with the original lockfile.

The precise updated cc, shlex, and find-msvc-tools versions remain unknown.
We preserve the original build script and disclose this build-tool limitation;
we do not represent the original lock as the actual post-build lock, or claim
an identical binary can be reproduced using it unchanged. General-purpose
toolchain components and their reconstruction are distinct from the library
source collection.

## Attribution materials

`crate-notices/` contains original license, copyright, NOTICE, patent, and author
files carried in the crates. Where a crate omits a separate license file, its
original package declaration and available source attribution are preserved in
an explicitly labeled supplemental package notice. Generic license texts are
under `crate-notices/LICENSE-TEXTS/`. Original profiling and valuable license
files omitted from their crate packages were recovered from the exact Git
revision recorded in each package. The profiling/profiling-procmacros crates
share the same upstream revision. The two winapi target packages retain their
original source-header attribution plus their parent project's license texts.

`CRATE-PACKAGE-METADATA.json` and `CRATE-NOTICES-MANIFEST.json` identify these
materials. The license collection covers the supplied source superset; presence
of a notice does not assert that the corresponding optional or test component
is linked into the distributed Windows DLLs.

## Compiler runtime materials

An embedded `/rustc/` source path in the distributed avcodec DLL identifies Rust
revision `0ef1bc386059596dada8fb65b50425aab2ea637a` (source version 1.100.0).
`compiler-runtime-notices/` preserves the Rust MIT, Apache, COPYRIGHT,
standard-library attribution, Unicode, and compiler-builtins license materials
from that revision. The compiler-builtins license includes the LLVM exception.
It also contains GCC 16.2.0 GPLv3 and GCC Runtime Library Exception 3.1 texts;
the upstream FFmpeg configuration identifies GCC 16.2.0. MinGW/winpthreads
materials are in the separately supplied MinGW dependency archive and notices.

`rust-stdlib-support/` additionally preserves all 31 registry source packages
from this Rust revision's `library/Cargo.lock`, with checksums, source URLs,
package declarations, and notices. This also includes optional and other-target
packages. In-tree Rust standard-library sources remain identified by the exact
Rust revision. The standard-library lock is not the rav1e application lock.

## Additional source-cache verification

The same-run librsvg source archive contains 352 vendored registry packages.
All 352 package checksums match its Cargo.lock. A scan hashed 18,879 vendor files;
every declared file hash matched, with no missing package or source file.
The required libjxl highway, libplacebo, Mbed TLS, GLib gvdb, and zimg graphengine
submodule source directories are populated. Empty optional libjxl directories
correspond to disabled tests/tools/codecs or libraries supplied by separate
dependency archives. The librsvg GIR regeneration repositories and glam
code-generator repositories are not required by the supplied library build.

Original upstream references:

- https://github.com/xiph/rav1e/tree/31435de9d76fddd38f6dcc31d4014574cebb2092
- https://doc.rust-lang.org/cargo/commands/cargo-update.html
- https://github.com/FFmpeg-Builds/FFmpeg-Builds/tree/d05871a37b5fc80e00714c708edec35c7b9ebfb0
- https://github.com/rust-lang/rust/tree/0ef1bc386059596dada8fb65b50425aab2ea637a
- https://github.com/gcc-mirror/gcc/tree/releases/gcc-16.2.0
