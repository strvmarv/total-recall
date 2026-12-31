# Publishing the Paseo plugin (Part 6)

Part 6 of the panel work, which is Part 5 of the first design
(`2026-12-28-paseo-plugin-design.md`). The plugin stops being installed from a folder only and becomes something other
total-recall users can install.

## Goals

- `@strvmarv/paseo-total-recall` on npm, released with total-recall, at the same version, by the same workflow run.
- A listing in Paseo's plugin registry.
- The docs and `PRIVACY.md` say how to get it and where memory text travels.

## Non-goals

- New panel features or changes to how the panel behaves.
- A separate version or release cycle for the plugin.
- A Chinese listing.

## Approaches

The open choice was the first publish. npm's trusted publishing is set up from an existing package's settings page, and
merging the branch releases it.

1. **A placeholder first (chosen).** The owner publishes an empty `0.0.0` by hand and sets up trusted publishing before
   the merge. The first real version is then published like every later one. Costs one empty version on npm.
2. Merge first, publish the first real version by hand. No empty version, but the first release is manual and has no
   provenance.

## The package

- `paseo/package.json` loses `private` and gains `description`, `license`, `repository` (with `directory: "paseo"`),
  `publishConfig.access: "public"`. The registry takes the listing owner from `repository`.
- `files` leaves out `*.test.js` and adds `OVERVIEW.md` and `assets/`. It has no runtime dependencies, so no
  shrinkwrap and no `build` command.
- A `LICENSE` copy is in `paseo/`, because npm packs only what is inside the folder.
- `paseo-plugin.json` gains `media`. `requirements.paseo` stays `>=0.22.4`.

## Version and release

- `paseo/package.json` and both version fields of `paseo/package-lock.json` join `VERSION_FILES` in
  `scripts/sync-version.js` and `release-please-config.json`. The branch sets them to the version `main` has.
- `release.yml` publishes the plugin from `paseo/` in a job of its own after the `publish` job, with `--provenance` and
  the same dist-tag rule, so a beta never becomes `latest`.
- A job of its own, because the plugin is optional: its failure leaves the release complete, and it can be re-run
  alone. A step inside `publish` would either hold back the release assets or, at its end, not be re-runnable, since
  immutable releases refuse a second upload.
- Both publish steps skip a version npm already has, so a re-run after a partial release can finish. (Builder's call.)
- Tests in `test:shim` check the package fields, that no test file is listed for packing, and the workflow step.

## The listing

- `paseo/OVERVIEW.md`: what it does, setup (total-recall installed, the two settings, Paseo 0.22.4, what was and was
  not tried), and what it reads, writes and sends. No install commands: the registry rejects them.
- Screenshots in `paseo/assets/`, taken in Paseo in English from throwaway sample data, with no real memory text,
  path or repository in view.
- The submission form opens a public issue in `getpaseo/plugins`. It is sent only after the owner approves its text,
  after the first real release.

## Docs

- `paseo/README.md`: install from npm (and from the registry once listed); the folder install moves to a development
  note.
- `README.md` and `docs/panel.md` point to it. `PRIVACY.md` says the plugin sends nothing itself, but memory text shown
  in the panel travels over Paseo's connection to each device the owner uses.
- `AGENTS.md`: the version list, the release flow and the Paseo rows stop saying "not published".

## Order

1. Merge `main` into the branch and resolve `PRIVACY.md` and `docs/panel.md`.
2. Build and review the changes above.
3. Owner: publish the `0.0.0` placeholder from an empty folder and add the trusted publisher (repository
   `strvmarv/total-recall`, workflow `release.yml`). The steps are given when the time comes.
4. Push and open one pull request for the whole panel, titled `feat: ...`. This differs from "one pull request per
   part": nothing was pushed while the parts were built. It is opened, and merged, only when the owner says so.
5. After the release: install from npm on the test daemon, then submit to the registry.

## Done when

- `npm view @strvmarv/paseo-total-recall` shows the released version.
- Installed from npm, `paseo plugin ls` shows it `running` and the panel works.
- The registry submission is open.
