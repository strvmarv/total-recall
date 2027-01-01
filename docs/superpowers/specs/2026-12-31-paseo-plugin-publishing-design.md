# Publishing the Paseo plugin (Part 6)

Part 6 of the panel work, which is Part 5 of the first design (`2026-12-28-paseo-plugin-design.md`). The plugin becomes
something other total-recall users can install.

## Decision

The plugin ships inside the main package, `@strvmarv/total-recall`, in its `paseo/` folder (decided 2027-01-01). It
only works alongside total-recall, so its users have total-recall already and a second package buys them little.

- With a global npm install: `paseo plugin install "$(npm root -g)/@strvmarv/total-recall/paseo"`. Nothing is
  downloaded, and the plugin is the version of the engine beside it.
- Otherwise: `paseo plugin install git:strvmarv/total-recall:paseo`. This also covers Claude Code installs, whose folder
  changes with every version.
- A registry listing uses the GitHub source, after the release, once the owner approves the submission text. Registry
  updates from GitHub are sent by hand.

## Goals and non-goals

- Goals: installable by other users; listed in Paseo's registry; docs and `PRIVACY.md` say how to get it and where
  memory text travels.
- Non-goals: new panel features; a second npm package; a version or release cycle of its own; a Chinese listing.

## Approaches

1. **Inside the main package, with GitHub for everyone else (chosen).** No release changes. Two ways to install.
2. GitHub only. One set of instructions, but installs follow `main` and download the repository.
3. A separate package, `@strvmarv/paseo-total-recall` (built first, then dropped). Small and auto-updating in the
   registry, but needs a placeholder publish, its own trusted publisher, a publish job and two more version files.
4. `npm:@strvmarv/total-recall:paseo`. Rejected: each install downloads about 380 MB of engines and model.

## What this needs

- The root `files` lists the plugin's runtime files, overview, README and screenshots, without tests or fixtures.
- The plugin has no runtime dependencies and no `build` command. Paseo installed and ran a copy with no
  `node_modules` (checked 2027-01-01, Paseo 0.22.4, Linux).
- `paseo/package.json` stays private. The release workflow and the version files do not change.
- `paseo/OVERVIEW.md` holds no install command; screenshots are in `paseo/assets/`.

## Not tried

An install from the published package or from GitHub (both need the release), and any of it on macOS or Windows.
