# AI and language models

## Introduction

`KScript.AI` lets a script ask a language model (Claude) a question and use the answer: draft a reply to a customer, sort a bug report into a category, pull the fields out of an invoice, or hold a conversation that remembers what was said. The model is a function call like any other, so its answer can go into a variable, a template, a database row or a test.

There are three ways in:

- **`@llm(prompt)`** asks one question and returns the answer. It fits inside an expression.
- **The `llm` statement** asks the same question with the prompt written as its text, and stores the answer in a variable.
- **`@chat(system)`** starts a conversation that keeps its history, so each question can build on the last.

All three take the same options: a system prompt, a schema for a structured answer, tools the model may call, the model and the most it may write.

## Setting up

The API key comes from the `ANTHROPIC_API_KEY` environment variable, never from the script, so a script can be shared without its key. A token in `ANTHROPIC_AUTH_TOKEN` works too, and so does the profile `ant auth login` saved, when the `ant` command is installed. `ANTHROPIC_BASE_URL` sends requests to another host, such as a company proxy.

```sh
export ANTHROPIC_API_KEY=sk-ant-...
kscript run triage.kscript
```

Scripts use `claude-opus-5-5` unless they ask for another model. `KSCRIPT_AI_MODEL` changes the default for every script run from that shell, and `model:` changes it for one call.

## Asking a question

`@llm(prompt)` sends the prompt and returns the model's answer as text. Fill the prompt in with double quotes, as any other text:

```kscript
import KScript.AI

$article = 'KScript 2 ships with graphs, grids and a step debugger.'
$summary = @llm("Summarise this in one short sentence: { $article }")
echo $summary          // an answer such as: KScript 2 adds graphs, grids and a debugger.
```

A model's answer changes from one run to the next, so the comments on this page show the kind of answer you get rather than an exact one. [Trying it without a key](#trying-it-without-a-key) shows how to get the same answer every time.

The `llm` statement asks the same question with the prompt written as its text, and `into:` names the variable for the answer. Use it when the prompt is long, or reads better as a block of text:

```kscript
import KScript.AI

$customer = { name: 'Ann', order: 42 }
llm(into: reply) "Write a two-line apology to { $customer.name } because order { $customer.order } is late."
echo $reply            // an answer such as: Hi Ann, sorry that order 42 is late...
```

## System prompts

A system prompt tells the model who it is and how to answer, separately from the question. Keep the rules there (tone, length, language) and the changing part in the prompt, so every call follows the same rules:

```kscript
import KScript.AI

$email = 'My parcel arrived damaged. What now?'
$reply = @llm($email, system: 'You answer customer emails for a tea shop. Be polite, and keep it under 50 words.')
echo $reply            // a short, polite answer about returning the damaged parcel
```

## Structured answers

Give a `schema` and the answer is a map with those fields, ready to use, instead of text you would have to pick apart. Each field is required, and its value says what it holds:

| Field value | The answer holds |
| --- | --- |
| `'string'`, `'number'`, `'int'`, `'bool'`, `'date'` | a value of that type |
| `'int 1-5'` | a whole number in that range |
| `'bug\|feature\|question'` | one of those words |
| `{ ... }` | a nested map with its own fields |
| `['string']` | a list |
| any other text, such as `'one line'` | text, described by those words |

```kscript
import KScript.AI

$report = 'The login page spins forever on Safari.'
$ticket = @llm("Triage this report: { $report }", schema: {
  category: 'bug|feature|question',
  urgency: 'int 1-5',
  summary: 'one line',
})
echo $ticket.category  // one of the three words the schema allows: bug here
echo $ticket.urgency   // a whole number from 1 to 5, such as 4
```

Because the fields are checked, `$ticket.category` is always one of the three words, so it can go straight into a `match` or a database column.

## Tools

Tools let the model look something up while it answers. A tool is one of your `fn` functions: its doc comment tells the model what it does, and its typed parameters tell it how to call it. The model decides when to call it, KScript runs it, and the model sees what it returned:

```kscript
import KScript.AI

/// The shipping status of an order.
fn order_status(id: int): string => $id == 42 ? 'shipped' : 'unknown'

$answer = @llm('Where is order 42?', tools: [@order_status])
echo $answer           // an answer such as: Order 42 has shipped.
```

If a tool throws an error, the model is told the error and can carry on, for example by telling the customer it couldn't find the order.

## Conversations

`@chat(system)` starts a conversation. Each `->ask(message)` sends a message and returns the answer, and the conversation keeps both, so the next question can refer back:

```kscript
import KScript.AI

$tutor = @chat('You are a patient maths tutor. Keep answers short.')
echo $tutor->ask('What is a prime number?')     // a short definition
echo $tutor->ask('Is 91 one?')                  // no, because 91 is 7 times 13: "one" means a prime, from the question before
echo $tutor.history->count()                    // four entries now: two questions and two answers
```

`->ask()` takes a `schema` too, for a structured answer in the middle of a conversation. `$chat.history` is the conversation so far as a list of `{ role, text }`, and `->reset()` forgets it but keeps the system prompt. [Chats](/reference/methods/chat) covers every method.

## Models and limits

`model:` picks the model for one call, and `max_tokens:` is the most the model may write (16,000 by default). A smaller limit keeps answers short and costs less:

```kscript
import KScript.AI

$title = @llm('Suggest a title for a post about brewing green tea.', model: 'claude-haiku-5-5', max_tokens: 50)
echo $title            // a short title, such as: Brewing Green Tea Without the Bitterness
```

## Handling errors

A problem with a model is an error of type `AI`: no API key, a request the model refused, or an answer cut off by `max_tokens`. Catch it to fall back to something else:

```kscript
import KScript.AI

$summary = 'No summary yet.'
try {
  $summary = @llm('Summarise this week’s orders in one line.')
} catch AI as e {
  echo "Couldn't ask the model: { $e.message }"
}
echo $summary
```

When Claude's safety checks decline a request, the request is first tried again on a fallback model, so a refusal reaches the script only when both decline.

## Trying it without a key

`@fake_llm(replies)` answers every AI call from a list of replies, or from a function of the prompt, instead of asking a model. Tests use it so they are fast, free and give the same answer every time, and it lets you try a script before you have a key:

```kscript
import KScript.AI

$fake = @fake_llm(['Order 42 has shipped.', { category: 'bug', urgency: 4 }])
echo @llm('Where is order 42?')                         // 'Order 42 has shipped.' because that is the first reply
echo @llm('Triage this.', schema: { category: 'bug|feature', urgency: 'int 1-5' }).category   // 'bug' because a map reply answers a schema
echo $fake->count()                                     // 2 because the script asked twice
```

[Faking a language model](testing.md#faking-a-language-model) shows how to use it in tests, and [Fake language models](/reference/methods/fake_llm) covers its methods.
