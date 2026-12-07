# Job chains

A chain runs jobs one after another, each starting only when the one before it has succeeded, such as charging a card, then shipping the order, then sending the receipt. A job in the chain that fails for good stops it, so a receipt is never sent for a card that wasn't charged. `@chain([jobs])` from `KScript.Queue` makes one. [Chains](../queues.md#chains) shows it with a worker.

## ->count()

`->count()` gives how many jobs are in the chain. Use it to report what will happen, or in a test to check a chain was built with every step:

```kscript
import KScript.Queue

job ChargeCard {
  order_id: int

  fn handle() {
    echo "Charged order {.order_id}"
  }
}

job ShipOrder {
  order_id: int

  fn handle() {
    echo "Shipped order {.order_id}"
  }
}

$steps = @chain([ChargeCard(order_id: 42), ShipOrder(order_id: 42)])
echo $steps->count()      // 2 because the chain holds the charge and the shipping
```

## ->dispatch()

`->dispatch(delay?, at?, queue?, connection?, after_commit?)` queues the chain's first job and gives what was queued; each of the others is queued when the one before it succeeds. The options are a [job's](job.md#-dispatch). With `@fake_queue()`, as in a test, the jobs are kept in order instead of run:

```kscript
import KScript.Queue

job ChargeCard {
  order_id: int

  fn handle() {
    echo "Charged order {.order_id}"
  }
}

job ShipOrder {
  order_id: int

  fn handle() {
    echo "Shipped order {.order_id}"
  }
}

$queue = @fake_queue()
$first = @chain([ChargeCard(order_id: 42), ShipOrder(order_id: 42)])->dispatch()
echo $first.job                                   // 'ChargeCard' because only the first job is queued at the start
echo $queue->dispatches()->map(.job)       // ['ChargeCard', 'ShipOrder'] because the fake queue keeps the whole chain in order
```

## ->run()

`->run()` runs the chain's jobs here and now, one after another, with no queue. An error stops the chain and reaches the caller, so the jobs after it don't run. Use it in a script that runs on its own, such as a nightly task:

```kscript
import KScript.Queue

job Backup {
  fn handle() {
    echo 'Backed up'
  }
}

job Tidy {
  fn handle() {
    echo 'Tidied old backups'
  }
}

echo @chain([Backup(), Tidy()])->run()        // null because run gives nothing back; each job printed its line in turn
```
