# Source in a text block

A text block labelled with a language, such as ```` ```ps1 ```` or ```` ```sql ````, holds source in that language: a PowerShell script, a SQL query, a config file. Its `.text` is the source and its `.format` the label. The methods below find and change parts of it and save it as a file with the right extension, so a script can write other programs' files.

## ->find()

`->find(text)` gives where the text first appears in the source, as a position counted from 0, or `-1` when it isn't there. Use it with [`->insert()`](#-insert) to add something next to a line you know:

````kscript
$script = ```ps1
  Write-Output before
  ```
echo $script->find('before')     // 13 because Write-Output and a space come first
echo $script->find('after')      // -1 because after isn't in the script
````

## ->insert()

`->insert(content, at?)` gives a copy with text added at a position counted from 0, or at the end when you give none. The block keeps its language, so you can keep changing it and save it:

````kscript
$script = ```ps1
  Write-Output before
  ```
echo $script->insert('# Example ', at: 0).text   // '# Example Write-Output before' because the text goes in at the start
````

## ->replace()

`->replace(search, replacement)` gives a copy with every exact match of the text replaced. Use it to fill in a value in a template file, such as a version number:

````kscript
$script = ```ps1
  Write-Output before
  ```
echo $script->replace('before', 'after').text   // 'Write-Output after' because before was swapped for after
````

## ->save()

`->save(path)` writes the source to a file, adding the language's extension when the path has none. Paths start from the script's folder:

````kscript
import KScript.IO

$script = ```ps1
  Write-Output before
  ```
$script->save('greet')
echo @read_text('greet.ps1')->trim()    // 'Write-Output before' because .ps1 was added from the block's label
````
