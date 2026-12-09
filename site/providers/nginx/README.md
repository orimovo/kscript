# Nginx

Runs nginx in front of a KScript project: it takes the requests, serves folders of files itself (release downloads, exported docs) and passes everything else to the project. It runs in its own container from the `nginxinc/nginx-unprivileged` image, read only and capped at 128 MB by default.

```sh
kscript provider add nginx
```

```kscript
import KScript.Run

/// The site, with nginx serving the downloads folder at /downloads/.
environment production {
  fn build(setup: Setup) => $setup
    ->run(in: Docker(image: 'ghcr.io/acme/site'), as: site, name: 'site-web', port: 8080)
    ->provide([Nginx(name: 'site-front', serve: { downloads: 'downloads' })])
}
```

Without a `config` of its own, Nginx writes one into `.kscript/nginx/<name>.conf`: it serves each folder in `serve` (with a listing) and passes every other request to the project, by the name it runs under (`->run(name:)`, else `app`). A project that needs more (redirects, caching, rate limits) gives its own `server { }` block as `config`, and any files it includes as `includes`, which go beside it in `/etc/nginx/`.

The folders in `serve` are in the project here, and in the deploy folder on a server (see the `server` provider), where `kscript deploy --upload` puts files.

| Field | Default | What it sets |
| --- | --- | --- |
| `name` | `'nginx'` | The service's name: what other containers, and a server's web front, reach it as |
| `version` | `'1.27-alpine'` | The `nginx-unprivileged` image's version |
| `port` | `8080` | The port nginx listens on |
| `config` | one Nginx writes | The project's own config, a `server { }` block |
| `includes` | `[]` | More config files the config includes |
| `serve` | `{}` | Folders nginx serves itself, by address: `{ v: 'v' }` serves the folder `v` at `/v/` |
| `networks` | `[]` | Networks made outside the project that nginx joins as well |
| `memory` | `'128m'` | The most memory nginx may use |
| `read_only` | `true` | `false` lets nginx write outside `/tmp` |
