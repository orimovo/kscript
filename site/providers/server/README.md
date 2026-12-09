# Server

Deploys a KScript project to any machine that has Docker, over SSH. `kscript deploy` builds the project's image, pushes it to its registry, copies the compose file into a folder on the machine, swaps the containers to the new image and waits for the environment's check. If the check doesn't pass in time, the image that ran before comes back. There is no deploy script or compose file to keep in the project.

```sh
kscript provider add server
```

## Use it in an environment

```kscript
import KScript.Run

/// The live shop, on our server, behind its web front.
environment production {
  fn build(setup: Setup) => $setup
    ->run(
      in: Docker(image: 'ghcr.io/acme/shop', read_only, memory: '256m'),
      as: site,
      name: 'shop-web',
      port: 8080,
      restart: unless_stopped,
    )
    ->check(path: '/up')
    ->deploy(to: Server(
      host: @env('DEPLOY_HOST'),
      key: @env('DEPLOY_SSH_KEY'),
      known_hosts: @env('DEPLOY_KNOWN_HOSTS'),
      folder: '/opt/shop',
      registry: { user: @env('REGISTRY_USER'), token: @env('REGISTRY_TOKEN') },
      secrets: ['APP_KEY'],
    ))
}
```

`@env()` reads the values from this machine's environment, so in CI they are the workflow's secrets and variables, and nothing is written to the project.

| Command | What it does |
| --- | --- |
| `kscript deploy` | Builds the image, tags it with the commit (`GITHUB_SHA`, else `git rev-parse HEAD`), pushes it, ships the compose file and the project files the containers mount, starts the new image and waits for `->check()` |
| `kscript deploy --plan` | Lists those steps without doing them |
| `kscript deploy --rollback` | Starts the image that ran before the last deploy again |
| `kscript deploy --upload dist --to v/0.63.0` | Copies `dist/` to `v/0.63.0` in the deploy folder as one compressed stream, replacing what was there in one step, then runs the `on_upload` scripts |

## Options

| Field | Default | What it sets |
| --- | --- | --- |
| `host` | none | The machine to deploy to |
| `user` | `'ubuntu'` | The user to sign in as: one in the `docker` group |
| `key` | this machine's own keys | The private key to sign in with, as text |
| `known_hosts` | trusted the first time, with a warning | The machine's host key, as `ssh-keyscan` prints it |
| `port` | `22` | The SSH port |
| `folder` | none | The folder on the machine the environment goes in, as a full path |
| `registry` | none | `{ user, token }` for the image's registry: this machine signs in to push, the machine to pull |
| `secrets` | `[]` | Variables made once on the machine, random, and kept there in `.secret`: the project's containers read them |
| `keep` | `3` | How many images the machine keeps for `--rollback` |
| `on_upload` | `[]` | Scripts in the project that run after `--upload`, in the deployed image, with the deploy folder as `@cwd()` |
| `wait` | `60s` | How long the check may take to pass once the containers start |

## On the machine

The deploy folder holds `compose.yaml`, the project files the containers mount (an nginx config, say), `.images` (the image running now), `.images.history` (the ones kept for `--rollback`, newest first), `.secret` and `.docker/`, the registry login, kept apart from the user's own. The check runs `curl` inside the project's container, against the setup's port and `->check()` path; without a check, the container running is enough.

A folder that something else deployed before (its own compose file and containers) can be moved over as it is: the first `kscript deploy` takes over a container that holds the name the environment gives its own (`->run(name:)`), and the image `kscript deploy` puts back on a failed check is only ever one it deployed itself.
