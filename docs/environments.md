# Environments: KScript.Run

## Introduction

A project runs in more than one place. On your machine it's a site you edit with the page reloading on save; on the server it's a service that starts again if it stops, beside a database, with real passwords. An **environment** says how the project runs in one of those places, in KScript, in one file: where it runs, what kind of process it is, the **providers** that come with it (a database, a web server, mail), its variables and its settings.

```kscript
import KScript.Run

/// Everyday development: the site on port 8080, reloading on save.
environment local(default) {
  fn build(setup: Setup) => $setup
    ->run(as: site, port: 8080, reload)
    ->provide([MySql])
    ->env(set: { APP_KEY: 'local-only-key' })
}
```

Save it as `environments/local.kscript`, beside `kscript.json`. From then on `kscript`, `kscript run` and `kscript run .` run the project the way it says, and print which environment they picked first:

```sh
kscript run   # ENV  local · marked default, then serves the site on port 8080
```

A project with no `environments` folder runs exactly as before: environments are something you add when you need them.

## Writing an environment

### The build function

An environment holds one function, `fn build(setup: Setup)`. It's given a fresh **setup** and fills it in; every method of the setup returns it, so the calls chain. Return the setup, or nothing. The parameter is called `setup`, not `env`, because `@env()` already reads environment variables.

Keep one environment per file in `environments/`, named for it: `environments/production.kscript` declares `environment production`. Each file starts with `import KScript.Run`, which brings `Setup`, `Provider` and `Host`.

### Where and how it runs: run()

`->run()` says where the project runs and what kind of process it is. Only the arguments you give change, so an environment that extends another changes one thing and keeps the rest.

| Argument | What it says |
| --- | --- |
| `in:` | Where it runs: `Host` (this machine, the default) or a runtime provider such as `Docker` |
| `as:` | `script` (runs and ends, the default), `site` (`kscript serve`) or `service` (keeps running) |
| `port:` | The port a site listens on |
| `name:` | The name a service runs under |
| `restart:` | When a service starts again: `no`, `on_failure` (the default), `always` or `unless_stopped`. Docker follows it. On this machine (`Host`), a site is started again after a crash in production, as `serve.restart` says (see [Staying up](http.md#staying-up)) |
| `entry:` | A script to run instead of the project's main script |
| `args:` | The arguments the entry script gets, as a list |
| `reload` | Start again when a file changes |

```kscript
import KScript.Run

/// The live shop: a service that starts again whenever it stops.
environment production {
  fn build(setup: Setup) => $setup->run(as: service, name: 'shop', restart: always)
}
```

### Providers: provide() and without()

A **provider** is a type that extends `Provider`: MySQL, Redis, Apache, a mail server. `->provide()` takes a list of them. Write the type on its own for its defaults (`MySql`), or with its options (`MySql(version: '8.4')`). A provider with the same name as one already there replaces it, so `stage` can ask for a newer database than the `production` it extends:

```kscript
import KScript.Run

/// Production's twin, trying the next MySQL first.
environment stage extends production {
  fn build(setup: Setup) => $setup->provide([MySql(version: '9.1')])
}
```

`->without([Postmark])` takes out a provider an environment it extends added.

When the environment is built, each provider's `fn provide(setup: Setup)` runs after every build, and adds what it brings: the service it needs (`->service()`), settings (`->config()`) and variables (`->env()`).

### Variables: env()

`->env()` deals with environment variables:

- `set:` gives values: `->env(set: { APP_KEY: 'local-only-key' })`.
- `require:` names variables that must be set before anything starts: `->env(require: ['DB_PASSWORD', 'MAIL_TOKEN'])`. Put their values in `.env.<name>` or the machine's environment. When one is missing, nothing starts and kscript says which: `production needs a variable that isn't set: DB_PASSWORD. Add it to .env.production or this machine's environment.`
- `file:` reads another file instead of `.env.<name>`: `->env(file: '.env.shared')`.

### Settings: config()

`->config()` gives settings to `$config`, laid over `kscript.<name>.json` and under `config.kscript`. Maps merge, so `{ mail: { from: 'shop@example.com' } }` keeps mail's other settings:

```kscript
import KScript.Run

/// The live shop, with debugging off and mail sent from the shop's address.
environment production {
  fn build(setup: Setup) => $setup
    ->run(as: service, name: 'shop')
    ->config({ app: { debug: false }, mail: { from: 'shop@example.com' } })
}
```

`kscript check` and the editor know these settings, so `$config.mail.from` is offered after `$config.` and isn't an error.

### Steps and health checks

`->steps(before:, after:)` runs commands before the project starts and after it stops: a command written as text, run by the system's shell, or a function.

```kscript
import KScript.Run

/// The live shop: the database is brought up to date before it starts.
environment production {
  fn build(setup: Setup) => $setup
    ->run(as: service, name: 'shop')
    ->steps(before: ['kscript db migrate --force'])
    ->check(path: '/up', every: 30s)
}
```

A step that fails (exit code not 0) stops the start, with its exit code. `->check(path:, every:, timeout:, tries:)` is the health check a runtime provider waits on.

### Extending another environment

`environment stage extends production` runs production's build first, then stage's, on the same setup. Anything stage doesn't change stays as production made it: its providers, variables, settings and steps.

```kscript
import KScript.Run

/// Production's twin, on its own port, with its own name in the title bar.
environment stage extends production {
  fn build(setup: Setup) => $setup
    ->run(name: 'shop-stage')
    ->config({ app: { name: 'Shop (stage)' } })
}
```

An environment can't extend itself or one that extends it; kscript names the circle.

## Which environment runs

kscript picks the environment the same way for `kscript`, `kscript run`, `kscript <file>` and `kscript env`. The first rule that answers wins:

1. `--env stage`, or `KSCRIPT_ENV=stage` in the machine's environment.
2. `KSCRIPT_ENV=stage` in the project's `.env` file.
3. The one `.env.<name>` file beside `kscript.json` whose name is an environment: with only `.env.stage` there, stage runs.
4. With more than one such file, the one marked `default`. None marked is an error that says how to choose.
5. With none, the environment marked `default`: `environment local(default)`.
6. Otherwise no environment: the project runs as it would without one.

`test` is never picked from a file: only `kscript test` runs in it. `--env none` runs the project with no environment, on this machine as it is. A name with only settings (`kscript.qa.json`, no `environments/qa.kscript`) still picks those settings, and runs the project as it is.

The first line kscript prints, on the error stream so a script's own output stays clean, says which environment and why:

```text
   ENV  stage · only .env.stage is here
```

## Running

`kscript` and `kscript run` run the project in the picked environment. On this machine (`in: Host`) that's:

1. Check the required variables.
2. Set the environment's variables and settings.
3. Run the `before` steps.
4. Start it: the `entry:` script with its `args:`, or the project's main script, or for a site, `kscript serve` on its port.
5. Run the `after` steps.

A script named on the command line, `kscript tools/report.kscript`, is a **one-off**: it runs with the environment's variables and settings, but not its steps, which are for starting the project.

In a runtime provider (`->run(in: Docker)`), the provider starts the project, or runs the one-off script inside, and the kscript there runs it as it is.

## Seeing what would happen

`kscript env` lists the environments and marks the one `kscript run` uses:

```sh
kscript env   # each environment, its file, default / extends / .env file, and which one runs and why
```

`kscript run --plan` builds the picked environment and shows what running it would do, without doing any of it:

```text
   ENV  stage · only .env.stage is here

   1  Check      variables DB_PASSWORD
   2  Runs in    this machine
   3  Provider   MySql
   4  Service    mysql (mysql:9.1) · port 3306 · expected to be running already
   5  Before     kscript db migrate --force
   6  Start      service shop-stage (restart: always)
   7  Settings   app, database (laid over kscript.stage.json)
```

## Deploying

`->deploy(to:)` says where `kscript deploy` puts an environment: a deploy provider, installed by name like any other. `Server` deploys a Docker image to any machine that has Docker, over SSH:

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
      folder: '/opt/shop',
      registry: { user: @env('REGISTRY_USER'), token: @env('REGISTRY_TOKEN') },
    ))
}
```

`kscript deploy` then builds the image, pushes it, copies the compose file to `/opt/shop`, swaps the containers to the new image and waits for `->check()`. If the check doesn't pass, the image that ran before comes back. The values come from `@env()`, so in CI they are the workflow's secrets, and nothing secret is in the project.

| Command | What it does |
| --- | --- |
| `kscript deploy` | Deploys the one environment that has a deploy provider. With more than one, name it: `kscript deploy stage` (or `--env stage`) |
| `kscript deploy --plan` | Builds the environment and lists the steps a deploy would take, without taking them |
| `kscript deploy --rollback` | Starts the version that ran before the last deploy again |
| `kscript deploy --upload dist --to v/0.65.3` | Copies a folder's files into the deploy folder, below the path `--to` names, replacing what was there in one step. The provider's upload steps run after it |

The first line says which environment and where it goes, and kscript exits with the provider's exit code:

```text
   ENV  production · the only environment with a deploy provider → Server
```

### Backing up the database

The `backups` provider dumps the database before each `kscript deploy` and every day while the project runs, and keeps the newest few. Put it after the database it backs up:

```kscript
import KScript.Run

/// The live shop, with its orders backed up.
environment production {
  fn build(setup: Setup) => $setup
    ->run(in: Docker(image: 'ghcr.io/acme/shop'), as: site, port: 8080)
    ->provide([
      Postgres(database: 'shop', password: @env('DATABASE_PASSWORD')),
      Backups(keep: 14),
    ])
    ->deploy(to: Server(host: @env('DEPLOY_HOST'), folder: '/opt/shop'))
}
```

Before the `Server` provider swaps anything, the backup goes into `/opt/shop/backups` as a gzipped SQL file named for when it was made, such as `2026-12-10-091512-shop-before-deploy.sql.gz`. A dump that fails stops the deploy, with nothing deployed. On the first deploy there is nothing running to back up yet, so it says so and carries on. A `backups` service beside the database makes one more every day, and once there are more than `keep`, the oldest go. It works with PostgreSQL, MySQL and MariaDB, and dumps with the database's own image, so the dump tool always matches the server:

| Option | What it does |
| --- | --- |
| `Backups(keep: 14)` | Keeps the newest 14 backups (7 by default) |
| `Backups(every: 6h)` | Makes a scheduled backup every six hours instead of every day |
| `Backups(not scheduled)` | Backs up only before deploys |
| `Backups(not before_deploy)` | Backs up only on the schedule |
| `Backups(folder: 'data/backups')` | Puts them in another folder of the deploy folder |
| `Backups(bucket: 'acme-backups', access_key: @env('BACKUP_ACCESS_KEY'), secret_key: @env('BACKUP_SECRET_KEY'))` | Copies the folder to an S3 bucket as well (any S3-compatible service with `endpoint:`), with the oldest removed there too |

Install it with `kscript provider add backups`. Its README has every option and how to restore a backup.

`kscript make deploy` writes an environment like this one for a project, beside its database, backed up as above when it goes to a server, and installs the providers it uses (see [Deploying a project](projects.md#deploying-a-project)). `Server` is one of four deploy providers: `Fly` deploys to Fly.io, `Kubernetes` to a cluster and `Systemd` to a Linux machine without Docker, and `kscript make deploy --to fly` (or `kubernetes`, `systemd`) writes the environment for one of those instead. An environment without `->deploy(to:)` can't be deployed; kscript says which line to add. A deploy provider is a type with `fn deploy(setup: Setup): int`, and `rollback(setup)`, `upload(setup, from, to)` and `plan(setup)` when it can do those.

## Writing a provider

A provider is a type that extends `Provider`, with `fn provide(setup: Setup)`. Save it in the project's `providers` folder, one per file: like [natives](types.md), every script in the project sees it without an import.

```kscript
import KScript.Run

/// Redis, for the cache and the queue.
type Redis extends Provider {
  version: string = '7'
  port: int = 6379

  fn provide(setup: Setup) {
    $setup->service(name: 'redis', image: "redis:{.version}", package: 'redis-server', ports: [.port])
    $setup->config({ cache: { driver: 'redis' }, queue: { connection: 'redis' } })
  }
}
```

`->service()` describes a process that runs beside the project: `image:` is what a container runs, `package:` what must be installed when it runs on the host, with its `ports:`, `command:` and `variables:`. `files:` puts files and folders at paths in its container, read only: `{ '/etc/nginx/conf.d/default.conf': 'deploy/nginx.conf' }`, each a path in the project here and in the deploy folder on a server. `folders:` puts folders there that it can write to, in the same way: `{ '/backups': 'backups' }`. `entrypoint:` is the program its container starts instead of its image's own, with `command:` as that program's arguments. `data:` is the folder it keeps its data in, which a runtime keeps between runs (a Docker volume), and `ready:` is a command that succeeds once it takes requests, so the project starts after it. `memory:` caps it (`'128m'`), `read_only` keeps it from writing anywhere but `/tmp`, and `networks:` names networks made outside the project that it joins as well. On a server, a service's ports are only reached from the project's own network; `public` publishes them on the server's own ports too, for a web front such as Caddy that answers the internet on 80 and 443:

```kscript
import KScript.Run

/// MySQL, for the shop's orders.
type MySql extends Provider {
  version: string = '8.4'

  fn provide(setup: Setup) {
    $setup->service(
      name: 'mysql',
      image: "mysql:{.version}",
      ports: [3306],
      variables: { MYSQL_DATABASE: 'shop', MYSQL_RANDOM_ROOT_PASSWORD: 'yes' },
      data: '/var/lib/mysql',
      ready: 'mysqladmin ping -h localhost'
    )
  }
}
```

A runtime provider such as Docker starts them; on this machine they're expected to be running already.

A provider can also have [hooks](#hooks-deploying-and-serving) that run when the project is deployed and while it is served. A provider that runs the project somewhere else also has `fn start(setup: Setup)` and `fn run_script(setup: Setup, script: string, args: list)`, and can have `stop`, `status` and `logs`. One that deploys has `fn deploy(setup: Setup): int`, and can have `rollback(setup)`, `upload(setup, from, to)` and `plan(setup)`, the list of steps `kscript deploy --plan` shows (see [Deploying](#deploying)). Docker, the web servers, databases and deploy targets are providers like this one, kept in the repositories that [`library-sources.json`](../library-sources.json) names, and installed by name with `kscript provider add`.

### Hooks: deploying() and serving()

A provider can also look after the project while it is deployed and while it runs, with two more methods. kscript calls each one on every provider that has it, with the setup:

- `fn deploying(setup: Setup)` runs when `kscript deploy` starts, before the deploy provider does anything. It can add what the deploy needs, or stop it: an error it throws ends the deploy with the provider's name and message, and nothing is deployed.
- `fn serving(setup: Setup)` runs inside the site once it answers requests, and again every day while it keeps running. It looks after the running site, such as getting its HTTPS certificate and renewing it before it expires. A hook that fails is written to the site's log, and the site keeps running.

```kscript
import KScript.IO
import KScript.Run

/// Writes the site's robots.txt from the environment it runs in.
type Robots extends Provider {
  fn provide(setup: Setup) {
  }

  fn deploying(setup: Setup) {
    if $setup.name == 'production' and not @exists(@join_path($setup.root, 'public')) {
      throw Validation "Production needs a public folder for robots.txt."
    }
  }

  fn serving(setup: Setup) {
    $rules = $setup.name == 'production' ? 'Allow: /' : 'Disallow: /'
    @write(@join_path($setup.root, 'public', 'robots.txt'), "User-agent: *\n{$rules}\n")
  }
}
```

A certificate provider (such as one for Let's Encrypt) uses both. The site's `serve.https` in `kscript.json` names the files it writes, and kscript serve starts with a stand-in certificate while they aren't there yet. Its `serving` hook answers the certificate authority's challenge with a file in `.well-known/acme-challenge/` (the one folder starting with a dot that kscript serve sends, and never redirects to HTTPS) and writes the certificate. kscript serve loads it as soon as the hook returns, with no restart. See [HTTPS](web.md#https) for the settings.

### Installing a provider

Docker, the web servers, databases and deploy targets are installed by name with `kscript provider add`. A provider goes into the project's `providers/` folder, so every environment can use it with no import:

```sh
kscript provider add docker
```

```kscript
import KScript.Run

/// Development in Docker, with the project folder mounted so a saved change shows at once.
environment local(default) {
  fn build(setup: Setup) => $setup
    ->run(in: Docker(mount), as: site, port: 8080, reload)
}
```

`Docker(mount)` sets the provider's true/false field by naming it, as a flag does for a method; `Docker(not mount)` sets it false.

A provider's full name has a namespace in front, which says whose provider it is: `kscript/docker` is KScript's own Docker provider. A name with no namespace, such as `docker`, means `kscript/docker`. Put a version after the name to choose a release; with none, you get the newest one.

```sh
kscript provider add docker              # kscript/docker, its newest release
kscript provider add kscript/docker      # the same provider, named in full
kscript provider add docker@1.2.0        # exactly 1.2.0
kscript provider add docker@1            # the newest 1.x release
```

Versions work as they do for libraries (see [Choosing a version](projects.md#choosing-a-version)): a pre-release is only installed when you name it in full, and a provider that has never been released installs from the newest commit on its repository's default branch.

The provider's source, version and commit are recorded under `providers` in `kscript.json`, keyed by its full name, such as `kscript/docker`. Commit `kscript.json`, and `kscript provider restore` puts the same commit of each provider back in `providers/` in a fresh checkout. `kscript provider update` moves every provider to its newest release; `kscript provider update docker` moves one, and `kscript provider update docker@1.4` moves it to the newest 1.4.x release.

```sh
kscript provider restore           # every provider in kscript.json, at its recorded commit
kscript provider update            # every provider, to its newest release
kscript provider update docker@1.4 # docker, to the newest 1.4.x release
```

#### Your own providers

The `kscript` namespace is KScript's own repository of providers, which [`library-sources.json`](../library-sources.json) names. To install providers your team publishes, give their repository a namespace of its own with `kscript repo add --as`. Its providers live in `providers/<name>/` folders, like KScript's:

```sh
kscript repo add acme/kscript-providers --as acme   # acme/... names a provider in acme/kscript-providers
kscript provider add acme/redis                     # install its redis provider
```

`kscript repo add` records the namespace in `.kscript/repos/`; commit it with `git add -f .kscript/repos` so teammates can install the same providers. A namespace can't be `kscript` or another of KScript's own, so a name such as `kscript/docker` always means the same provider.

Each provider installs into `providers/<name>/`, without its namespace, because that folder name is what an environment uses (`Docker(mount)` comes from `providers/docker/`). So two namespaces can't both put a `redis` provider in one project: `kscript provider add` says which one is already there. A library and a provider can share a name, because libraries go in `lib/` and providers in `providers/`, but one repository can't publish both under the same name, so `kscript provider add` refuses a name that is also a library in its repository.

## Running other programs: @run()

`@run()` runs another program and waits for it. Its output goes to the terminal as it runs; `capture` keeps it instead:

```kscript
import KScript.Run

$commit = @run('git', args: ['rev-parse', '--short', 'HEAD'], capture)
echo "Building {$commit.output->trim()}" // 'Building 3f2a9c1': the short hash git printed
```

A program that fails stops the script with what it said, unless you write `allow_failure` and read `.code` yourself. `folder:` is where it runs (the script's folder by default), `variables:` adds environment variables and `input:` is written to it.
