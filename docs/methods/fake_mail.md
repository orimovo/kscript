# Fake mail

A fake mail box catches the mail a script sends instead of delivering it, so a test can check what would have gone out: to whom, with which subject, and whether it was queued. `@fake_mail()` from `KScript.Mail` turns it on and gives the box; every `@send_mail()` after that lands in it. Each message is a map of `to`, `cc`, `bcc`, `from`, `reply_to`, `subject`, `html`, `text`, `view`, `attachments` and `is_queued`. [Testing mail](../mail.md#testing-mail) shows it in a test.

Wherever a method takes an address, a user record works too: its email is used.

## ->clear()

`->clear()` forgets the mail caught so far and gives how many messages there were. Use it between two steps of a test, so the second step's checks only see the second step's mail:

```kscript
import KScript.Mail

$mail = @fake_mail()
@send_mail(to: 'joan@example.com', from: 'shop@example.com', subject: 'Welcome', text: 'Hi Joan')
echo $mail->clear()       // 1 because one message was caught
echo $mail->count()       // 0 because clearing forgot it
```

## ->count()

`->count()` gives how many messages were sent, queued or not. One message to two people counts once. It is the quickest check that a step sent what it should, and nothing more:

```kscript
import KScript.Mail

$mail = @fake_mail()
@send_mail(to: ['joan@example.com', 'ada@example.com'], from: 'shop@example.com', subject: 'Sale', text: 'Half price')
echo $mail->count()       // 1 because one message went to both people
```

## ->count_of()

`->count_of(to)` gives how many messages went to one address, as `to`, `cc` or `bcc`. Use it to check that someone isn't sent the same reminder twice:

```kscript
import KScript.Mail

$mail = @fake_mail()
@send_mail(to: 'ada@example.com', from: 'shop@example.com', subject: 'Receipt', text: 'Thanks')
@send_mail(to: ['joan@example.com', 'ada@example.com'], from: 'shop@example.com', subject: 'Sale', text: 'Half price')
echo $mail->count_of('ada@example.com')       // 2 because Ada was sent both messages
echo $mail->count_of('joan@example.com')      // 1 because Joan was only sent the sale
```

## ->has_sent()

`->has_sent(to)` is true when any message went to the address, as `to`, `cc` or `bcc`. It reads well in a test's `expect`, such as checking that signing up sends a welcome:

```kscript
import KScript.Mail

$mail = @fake_mail()
@send_mail(to: 'joan@example.com', bcc: 'records@example.com', from: 'shop@example.com', subject: 'Welcome', text: 'Hi Joan')
echo $mail->has_sent('joan@example.com')          // true because Joan was the to address
echo $mail->has_sent('records@example.com')       // true because bcc counts too
echo $mail->has_sent('bo@example.com')            // false because nothing went to Bo
```

## ->queued()

`->queued(to?)` gives the messages sent with `queue`, which a real app hands to a worker instead of sending while the page waits, or only those to one address. Use it to check slow mail, such as a monthly report, isn't sent during the request:

```kscript
import KScript.Mail

$mail = @fake_mail()
@send_mail(to: 'joan@example.com', from: 'shop@example.com', subject: 'Receipt', text: 'Thanks')
@send_mail(to: 'joan@example.com', from: 'shop@example.com', subject: 'Monthly report', text: 'Attached', queue)
echo $mail->queued()->map(.subject)       // ['Monthly report'] because only that one was sent with queue
```

## ->sent()

`->sent(to?)` gives every message caught so far, queued or not, or only those to one address. Each is a map, so you can check any part of it, such as the subject or the text:

```kscript
import KScript.Mail

$mail = @fake_mail()
@send_mail(to: 'joan@example.com', from: 'shop@example.com', subject: 'Welcome', text: 'Hi Joan')
@send_mail(to: 'ada@example.com', from: 'shop@example.com', subject: 'Receipt', text: 'Thanks')
echo $mail->sent()->map(.subject)                         // ['Welcome', 'Receipt'] because both were caught, in order
echo $mail->sent('ada@example.com')->first().text         // 'Thanks' because only Ada's receipt went to her
```
