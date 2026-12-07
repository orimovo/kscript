# Progress bars

A progress bar shows how far through a job a script is, such as copying a folder of photos, so whoever runs it can see it hasn't stalled. `progress(into: bar, total: n) "Label"` from `KScript.Terminal` shows one and keeps it in `$bar`. Its fields are `.current` (the steps done), `.total` and `.label`. At a terminal the bar is redrawn in place; when output is piped or tested, it writes one line once it reaches the total. [Terminal output](../language.md#terminal-output) shows it beside the other terminal commands.

## ->advance()

`->advance(by?)` moves the bar on by a number of steps, 1 when you leave it out, and gives the bar back. Call it once per item as you work through a list; reaching the total finishes the bar and writes its line with how long the job took:

```kscript
import KScript.Terminal

$photos = ['beach.jpg', 'harbour.jpg', 'pier.jpg', 'sunset.jpg']
progress(into: bar, total: $photos->count()) "Copying photos"
$bar->advance()
echo $bar.current         // 1 because one photo is copied
$bar->advance(2)
echo $bar.current         // 3 because by: 2 moved it two steps
echo $bar.total           // 4 because the total is how many photos there are
$bar->advance()
```
