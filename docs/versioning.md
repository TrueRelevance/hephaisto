# Versioning

Read this before you touch a build script, the floor, or cut a release candidate.

## Versioning: `minver-cli` reads no props file, so pass `-p` AND `-m`

`minver-cli` does not read `Directory.Build.props` at all. Every setting in there is invisible
to it, and it substitutes its own defaults silently. Two of them matter:

```sh
dotnet minver -t v                       # 0.0.0-alpha.0.47   <- WRONG twice, and looks fine
dotnet minver -t v -p main.0             # 0.2.1-main.0.20    <- right phase, wrong floor
dotnet minver -t v -p main.0 -m 0.3      # 0.3.0-main.0.20    <- what MSBuild stamps
```

`-p` matches `MinVerDefaultPreReleaseIdentifiers`; `-m` matches `MinVerMinimumMajorMinor`,
which is the floor a human raises when a milestone starts. Without `-m` the CLI keeps
auto-incrementing the patch from the last tag, so after `v0.2.0` it insists on `0.2.1` however
much the release actually contains.

Get this wrong in a build script and the image tag disagrees with the assembly inside it, which
surfaces as `/api/version` reporting something the registry has never heard of. **The `-m` form
is worse than that**, and it was live until 2026-08-30: `scripts/e2e/lib/build.sh` derives an rc
tag from this command, so it would have PUSHED `v0.2.1-rc1` for the v0.3.0 release - and
`release.yml`'s own guard would then refuse to publish, because MinVer under MSBuild disagrees
with the tag. A permanent public tag with nothing behind it.

**Do not hardcode the floor.** All four call sites - `ci.yml`, `release.yml`, `nightly.yml` and
`build.sh` - read it out of `Directory.Build.props`:

```sh
M=$(sed -n 's:.*<MinVerMinimumMajorMinor>\(.*\)</MinVerMinimumMajorMinor>.*:\1:p' \
      Directory.Build.props | head -1)
V=$(dotnet minver -t v -p main.0 ${M:+-m "$M"})
```

**Release candidates need no special handling.** `v0.0.1-rc1` is just a tag; MinVer resolves it
to `0.0.1-rc1` and the release workflow branches on `case "$V" in *-*)` to withhold the moving
image tags and mark the GitHub release prerelease. Measured, not assumed:

```
tag v0.0.1-rc1   -> 0.0.1-rc1      + 2 commits -> 0.0.1-rc1.2
tag v0.0.1-rc2   -> 0.0.1-rc2
tag v0.0.1       -> 0.0.1          + 2 commits -> 0.0.2-main.0.2
```

Note the second column: while an rc is the newest tag, main builds are `0.0.1-rc1.N`, not
`0.0.2-main.0.N`. MinVer appends height to an existing prerelease rather than incrementing past
it. Harmless - the ordering is still correct - but do not "fix" it.

The dev image reports `0.0.0-dev` on purpose: there is no `.git` inside the build context,
and a dev image reporting a release-shaped number is how a dev build gets mistaken for a
release in a screenshot.
