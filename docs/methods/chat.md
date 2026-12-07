# Chats

A chat is a conversation with a language model that remembers what was said, so a follow-up question such as "And grass?" makes sense. `@chat(system?)` from `KScript.AI` starts one; the system text sets how the model should answer, such as "Answer in one word". `.history` lists the messages so far, each a map of `role` (`user` or `assistant`) and `text`. For one question with nothing to remember, `@llm()` is shorter. [AI](../ai.md) covers which model is used and how to set it.

The examples use `@fake_llm()`, which answers with the replies you give it instead of calling a model, so they run the same way every time with no key or network. Tests use it the same way.

## ->ask()

`->ask(message, schema?)` sends a message and gives the model's answer, keeping both in the history so the next question has the whole conversation. With a `schema`, the model is asked to answer in that shape and the answer comes back as a map, ready to use:

```kscript
import KScript.AI

@fake_llm(['Blue', 'Green', '{ "stars": 5 }'])
$chat = @chat('Answer in one word.')
echo $chat->ask('What colour is the sky?')        // 'Blue' because that is the model's first reply
echo $chat->ask('And grass?')                     // 'Green' because the history lets the model see what And means
echo $chat.history->count()                       // 4 because each question and each answer is kept
$rating = $chat->ask('Rate this review: Loved it!', schema: { stars: 'int 1-5' })
echo $rating.stars                                // 5 because the schema turned the answer into a map
```

## ->reset()

`->reset()` forgets the conversation and gives the chat back, keeping its system text. Use it when the subject changes, such as a support assistant moving on to the next customer, so earlier answers don't steer the new ones:

```kscript
import KScript.AI

@fake_llm(['Noted', 'Seven'])
$chat = @chat('You are a helpful assistant.')
$chat->ask('Remember the number 7.')
echo $chat.history->count()               // 2 because one question and one answer were kept
echo $chat->reset().history->count()      // 0 because reset forgot both
```
