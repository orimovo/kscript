# Working on KScript

Every change to a feature that people can write in KScript requires an editor regression test. Follow the [editor test requirements](docs/contributing.md#editor-regression-tests) for completion, type filtering and highlighting.

Every change to what the docs show (a guide, a doc comment, a built-in's description or example) must add its translations in the same pull request: CI's `Docs translations` check fails while any piece has none. You translate them yourself; nothing calls a model's API. Follow [Translating the docs](site/_docs/README.md#translating-the-docs).

When one change builds on another, open them as a stack rather than one large pull request (each based on the branch of the one below it); the stack is registered, queued and landed together for you once every member is ready. Follow [the merge queue](docs/contributing.md#the-merge-queue).
