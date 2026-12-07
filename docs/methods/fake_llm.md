# Fake language models

A fake language model answers `@llm()`, `@chat()` and every other AI call with replies you choose, instead of calling a real model. Tests use it so they run quickly, cost nothing, need no key and give the same answer every time. `@fake_llm(replies)` from `KScript.AI` turns it on: give a list of replies to use in turn, or a function that works out a reply from each prompt. It also keeps what the script asked, so a test can check the prompt was built right. [AI](../ai.md) covers the real models.

## ->count()

`->count()` gives how many times the script asked the model. Use it to check that something is cached or skipped, such as a summary that should only be made once:

```kscript
import KScript.AI

$fake = @fake_llm(['A short summary', 'Another'])
@llm('Summarise this article.')
echo $fake->count()       // 1 because the script asked once
@llm('Summarise it again.')
echo $fake->count()       // 2 because each call is counted
```

## ->prompts()

`->prompts()` gives the text of each question the script sent, oldest first. Use it to check what your code put into a prompt, such as the customer's name in a reply it drafts:

```kscript
import KScript.AI

$fake = @fake_llm(fn(prompt) => $prompt->upper())
echo @llm('hello there')          // 'HELLO THERE' because the function makes each reply from its prompt
echo $fake->prompts()             // ['hello there'] because that is what the script asked
```
