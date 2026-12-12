# kscript.orimovo.co.uk

The KScript website, written in KScript and served by `kscript serve`.

```sh
kscript serve site          # then open the address it prints
kscript check site
```

- `index.html`, `download.html`, `releases.html`, `benchmarks.html` and `_404.html` are the pages,
  in `_layout.html`.
- `_components/` holds the logo, the code windows, the copy-a-command line and
  the install switcher, a live component that changes on the server.
- The code windows colour the examples, which are real files in `_examples/`,
  with `->highlight`, the same colours as the editor. `lib/releases.kscript`
  reads the published releases.
- The words are in `locales/<language>.json`: English (`en.json`) and nine
  translations (Spanish, Simplified Chinese, French, German, Brazilian
  Portuguese, Italian, Japanese, Russian and Korean). `/fr/download` is the download
  page in French, and an address without a prefix is always English.
  `lib/i18n.kscript` lists the languages for the header's switcher and the
  `hreflang` links. Each page starts by fixing its language from the address
  (`@page_language`), and sends a visitor whose `orimovo_lang` cookie names
  another language to that language's address (`@language_redirect`); `?lang=`
  in the address, which other Orimovo sites add to their links, moves any page
  to that language. The switcher and `?lang=` set that cookie on
  `orimovo.co.uk`, holding just the language (`pt`, `zh`), so the other Orimovo
  sites share the choice. A new string goes in `en.json` and every other file; a missing one
  shows in English. Release notes stay in English; the docs are
  translated too (see `_docs/README.md`).
- The homepage's benchmark section and `benchmarks.html` (every result, how it
  was run, and the fine print) read `_data/benchmarks.json`: the date, the
  machine, the load settings, how each server was set up and every result from
  one run of `benchmarks/web/run.py` (servers with `"chart": true` get bars on
  the homepage; every server is on the page). Run the
  [Web benchmarks workflow](../.github/workflows/web-benchmarks.yml) with a release
  tag and copy the successful run's `benchmarks.json` from the `web-benchmarks` artifact.
  `site.js` races the bars out when the section scrolls into view.
- The script benchmark summary and tables read `_data/script-benchmarks.json`.
  Run [Script benchmarks](../.github/workflows/script-benchmarks.yml) on master
  with the same release tag. It checks the release binaries and outputs across
  Linux, Windows and Intel macOS. Copy `script-benchmarks.json` from the
  `script-benchmarks` artifact. The three `samples-*` artifacts hold the raw timings.
  Check both datasets against their runs and open a pull request with the JSON files.
  The Site workflow publishes the pages after that pull request merges.
- `assets/site.ks.css` is the glass stylesheet, and `assets/docs-theme.ks.css`
  dresses the docs in it. Both read their colours from `_data/palette.json`.
  The fonts are Nunito Sans and JetBrains Mono (SIL Open Font License).

On the server, nginx sits in front: it serves every release's files at
`/v/<version>/` and every release's docs, written by `kscript docs
--export-to`, at `/docs/<version>/` (`/docs/` is the newest), and passes
everything else to this site. The download page reads `_releases/index.json`,
which is the server's `v/index.json` mounted in; without it the site still
works, it just names no version.

All of that is the `production` environment,
[`environments/production.kscript`](environments/production.kscript): the site
runs in Docker, `Nginx` (with `_deploy/nginx.conf`) is in front, and `Server`
deploys it to `/opt/kscript-site`. The providers are installed in `providers/`
(`kscript provider add docker`, `server`, `nginx`), and `kscript.json` pins the
KScript release the image runs.

```sh
kscript deploy --plan                          # what a deploy would do
kscript deploy                                 # build, push, swap, check
kscript deploy --upload dist --to v/0.65.0     # a release's files
kscript deploy --rollback                      # the image before
```

`site.yml` runs these. After each upload the environment's `on_upload`,
`_deploy/index.kscript`, rewrites `v/index.json` and `docs/versions.json` and
points `v/latest` and `docs/latest` at the newest release.
