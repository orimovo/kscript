# Docker

Runs a KScript project in Docker: an image with kscript and the project in it, and a container for each service the other providers describe (MySQL, Redis), all started together by Docker Compose. There is no Dockerfile to keep by hand: the provider writes its `Dockerfile` and `compose.yaml` into `.kscript/docker/` from the environment each time it starts.

```sh
kscript provider add docker
```

## Use it in an environment

```kscript
import KScript.Run

/// Development in Docker, with the project folder mounted so a saved change shows at once.
environment local(default) {
  fn build(setup: Setup) => $setup
    ->run(in: Docker(mount), as: site, port: 8080, reload)
    ->env(set: { APP_KEY: 'local-only-key' })
}
```

`kscript run` then builds the image and starts the project. A site or a script runs in the foreground and its exit code is returned; a service (`as: service`) starts in the background and keeps running. `kscript run tools/report.kscript` runs one script in a new container, with the services it needs.

## Options

| Field | Default | What it sets |
| --- | --- | --- |
| `kscript` | kscript.json's `"kscript"`, else the newest | The kscript release the image installs, such as `'0.63.0'` |
| `source` | `false` | Build kscript from that release's tag in the image instead of downloading it: `Docker(source)` |
| `base` | `'debian:bookworm-slim'` | The image the project's image is built on |
| `packages` | `[]` | More system packages to install, by their Debian names: `packages: ['git', 'imagemagick']` |
| `mount` | `false` | Mount the project folder into the container instead of copying it into the image: `Docker(mount)` |
| `project` | the service name, else the folder's | The Compose project name, which names the containers |
| `image` | none | The name the image is pushed and pulled as when the project is deployed (see the `server` provider): `'ghcr.io/acme/shop'` |
| `include` | `[]` | Folders beside the project the image needs too: `include: ['../public']` |
| `files` | `{}` | Files and folders put at paths in the container, read only: `{ '/app/_releases': 'v' }`. Each is in the project here, and in the deploy folder on a server |
| `read_only` | `false` | Keep the container from writing anywhere but `/tmp` and KScript's data volume, with no extra privileges |
| `memory` | none | The most memory the container may use: `'256m'` |
| `networks` | `[]` | Networks made outside the project that the container joins as well |

## What the container gets

- `KSCRIPT_ENV` set to the environment's name, and the environment's settings in `KSCRIPT_ENVIRONMENT_CONFIG`, laid over `kscript.<env>.json`.
- The environment's variables, and the project's `.env` and `.env.<name>` when they exist.
- The port the setup runs on, a restart policy for a service, and a health check when the setup has `->check(path: '/up')`.
- A `kscript_data` volume for KScript's storage (and the runtime it unpacks), so data outlives a rebuilt container and a read-only container still works.
- `->run(name:)` as its container's name, so a front such as nginx reaches it by that name.

## Deploying

A deploy provider such as `server` builds the image with `build_image(setup, tag)` and runs it from `compose_file(setup, image:)`: the same file, with the built image in place of the build, the paths in the deploy folder, a restart policy, nothing published on the server's own ports, and `.secret` read for the variables the server keeps.

`stop`, `status` and `logs` run `docker compose down`, `ps` and `logs` for the project.
