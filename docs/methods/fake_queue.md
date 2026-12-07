# Fake queues

A fake queue keeps the jobs a script dispatches instead of queuing or running them, so a test can check what would have been queued: which jobs, with which fields, and with what delay. `@fake_queue()` from `KScript.Queue` turns it on and gives it; every `->dispatch()` after that lands in it. [Testing jobs](../queues.md#testing-jobs) shows it in a test.

The examples use this job:

```kscript file=jobs/send-welcome.kscript
import KScript.Queue

/// Sends the welcome email to a new user.
job SendWelcome(queue: 'mail') {
  email: string

  fn handle() {
    echo "Welcomed {.email}"
  }
}
```

## ->clear()

`->clear()` forgets the jobs dispatched so far and gives how many there were. Use it between two steps of a test, so the second step's checks only see the second step's jobs:

```kscript
import KScript.Queue
import "jobs/send-welcome.kscript"

$queue = @fake_queue()
SendWelcome(email: 'joan@example.com')->dispatch()
echo $queue->clear()      // 1 because one job was dispatched
echo $queue->count()      // 0 because clearing forgot it
```

## ->count()

`->count()` gives how many jobs were dispatched, of any kind. It is the quickest check that a step queued what it should and nothing more:

```kscript
import KScript.Queue
import "jobs/send-welcome.kscript"

$queue = @fake_queue()
SendWelcome(email: 'joan@example.com')->dispatch()
SendWelcome(email: 'ada@example.com')->dispatch()
echo $queue->count()      // 2 because two welcomes were dispatched
```

## ->count_of()

`->count_of(job)` gives how many jobs of one kind were dispatched. Name the job's type, such as `SendWelcome`. Use it when a step queues several kinds of job and you care about one:

```kscript
import KScript.Queue
import "jobs/send-welcome.kscript"

job ResizePhoto {
  photo: string

  fn handle() {
    echo "Resized {.photo}"
  }
}

$queue = @fake_queue()
SendWelcome(email: 'joan@example.com')->dispatch()
ResizePhoto(photo: 'joan.jpg')->dispatch()
echo $queue->count_of(SendWelcome)    // 1 because one of the two jobs was a welcome
```

## ->dispatches()

`->dispatches(job?)` gives what each dispatch asked for, of every job or only one kind: its `job`, `queue`, `connection`, `delay` (in seconds) and `available_at`. Use it to check a job was delayed or sent to the right queue:

```kscript
import KScript.Queue
import "jobs/send-welcome.kscript"

$queue = @fake_queue()
SendWelcome(email: 'joan@example.com')->dispatch(delay: 1h)
$asked = $queue->dispatches(SendWelcome)->first()
echo $asked.queue         // 'mail' because that is the job's own queue
echo $asked.delay         // 3600 because an hour is 3600 seconds
```

## ->pushed()

`->pushed(job?)` gives the jobs dispatched so far, of every kind or only one, as the jobs themselves, so you can read their fields. Use it to check a job was given the right data:

```kscript
import KScript.Queue
import "jobs/send-welcome.kscript"

$queue = @fake_queue()
SendWelcome(email: 'joan@example.com')->dispatch()
SendWelcome(email: 'ada@example.com')->dispatch()
echo $queue->pushed(SendWelcome)->map(.email)     // ['joan@example.com', 'ada@example.com'] because both were dispatched, in order
```

## ->run_all()

`->run_all()` runs the dispatched jobs here, in order, along with any jobs they dispatch, then forgets them, and gives how many ran. Use it when a test should check both what was queued and what the jobs do:

```kscript
import KScript.Queue
import "jobs/send-welcome.kscript"

$queue = @fake_queue()
SendWelcome(email: 'joan@example.com')->dispatch()
echo $queue->run_all()    // 1 because the one job ran, and printed its line
echo $queue->count()      // 0 because jobs that ran are forgotten
```
