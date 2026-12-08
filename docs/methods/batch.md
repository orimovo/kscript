# Job batches

A batch dispatches many jobs together and keeps count as they finish, which suits work split into small pieces, such as importing a file one row per job. You can name a job to run when the batch ends, and ask how far it has got from anywhere, such as a page with a progress bar. `@batch([jobs])` from `KScript.Queue` makes one. A dispatched batch has `.id`, `.total`, `.pending`, `.processed`, `.failed_count`, `.failed_ids`, `.progress` (0 to 100), `.is_finished` and `.finished_at`. [Batches](../queues.md#batches) shows it with a worker.

The examples dispatch on the `sync` connection, which runs each job at once, so their counts are final straight away. Row 2 of the import has a mistake, to show what happens when a job fails:

```kscript file=jobs/import.kscript
import KScript.Queue

job ImportRow {
  row: int

  fn handle() {
    if .row == 2 => @fail_job('Row 2 has no email')
    echo "Imported row {.row}"
  }
}

job ImportFinished {
  fn handle() {
    echo 'Import finished'
  }
}

job ImportFailed {
  fn handle() {
    echo 'Import failed: someone should look at it'
  }
}
```

## ->catch()

`->catch(job)` names the job to dispatch when the first job of the batch fails, and gives the batch back to chain on. Use it to tell someone at once, rather than when the whole batch is done. The other jobs still run:

```kscript
import KScript.Queue
import "jobs/import.kscript"

$batch = @batch([ImportRow(row: 1), ImportRow(row: 2)])->catch(ImportFailed())->dispatch(connection: 'sync')
echo $batch.failed_count      // 1 because row 2 failed, and ImportFailed ran
echo $batch.processed         // 2 because a failed job still counts as processed
```

## ->dispatch()

`->dispatch(queue?, connection?, after_commit?)` queues every job of the batch and gives the batch, with its `id`. Keep the id to look the batch up later with `@queue()->batch(id)`. Inside a transaction it waits for the commit, as a job does:

```kscript
import KScript.Queue
import "jobs/import.kscript"

$batch = @batch([ImportRow(row: 1), ImportRow(row: 3)])->dispatch(connection: 'sync')
echo $batch.total             // 2 because the batch has two jobs
echo $batch.progress          // 100 because on sync both jobs ran as they were queued
echo $batch.is_finished       // true because nothing is left to run
```

## ->finally()

`->finally(job)` names the job to dispatch once every job of the batch has run, whether or not they succeeded, and gives the batch back. Use it for clean-up that must always happen, such as deleting the uploaded file:

```kscript
import KScript.Queue
import "jobs/import.kscript"

$batch = @batch([ImportRow(row: 1), ImportRow(row: 2)])
  ->catch(ImportFailed())
  ->finally(ImportFinished())
  ->dispatch(connection: 'sync')
echo $batch.is_finished       // true because every job ran, and then ImportFinished did, even though row 2 failed
```

## ->then()

`->then(job)` names the job to dispatch once every job of the batch has succeeded, and gives the batch back. Use it for the step that only makes sense when everything worked, such as emailing "your import is ready":

```kscript
import KScript.Queue
import "jobs/import.kscript"

$batch = @batch([ImportRow(row: 1), ImportRow(row: 3)])->then(ImportFinished())->dispatch(connection: 'sync')
echo $batch.failed_count      // 0 because both rows imported, so ImportFinished ran
```
