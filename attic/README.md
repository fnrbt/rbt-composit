# attic — parked code, not deleted

Code we've decided not to ship right now but don't want to lose lives here
instead of being `git rm`'d. The rule:

- **Trimming a feature?** Move its file(s) here (preserve the path under
  `attic/`, e.g. `attic/src/Xdg/Thumbnails.fs`) and drop the `<Compile Include>`
  line from the `.fsproj`. The code stays readable and revivable; the build
  stops compiling it.
- **Reviving?** Move it back and restore the `.fsproj` line.
- Nothing in `attic/` is referenced by any `.fsproj`, so it never affects the
  build. Treat it as a holding pen, not a second source tree.

Why a directory instead of git history: it keeps parked-but-plausible code one
`mv` away and visible in the tree, which matches how this project is being built
out — broad first, then trimmed back to what's actually used.
