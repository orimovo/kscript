# Markdown values

A markdown value is Markdown source written in a ```` ```markdown ```` fence (or ```` ```md ````), such as a page of notes or a blog post. It needs no import to make; `.text` is its source. Import `KScript.Document` for the methods here, which search and change the source, count its words and pages, and save it as Markdown, PDF, Word, LaTeX or HTML. A markdown value is a document already, so it can go anywhere a [document](document.md) can. [Documents from source](../documents.md#documents-from-source) shows it beside LaTeX.

Methods that change it give a new value and leave the first alone.

## ->find()

`->find(text)` gives where text first appears in the source, counting from 0, or -1 when it isn't there. The source includes the Markdown marks, such as `#` and `*`, so a position from `->find()` is the right one for [`->insert()`](#-insert):

````kscript
import KScript.Document

$notes = ```markdown
# Launch notes

Some *ideas* for the launch.
```
echo $notes->find('ideas')        // 22 because the heading line, a blank line and 'Some *' come first
echo $notes->find('budget')       // -1 because the notes don't mention a budget
````

## ->insert()

`->insert(content, at?)` gives a copy with text or more Markdown added at a position in the source, counting from 0, or at the end without one. Use it to add a line to notes kept in a file, such as a new item at the bottom of a changelog:

````kscript
import KScript.Document

$notes = ```markdown
# Launch notes

Ship on Friday.
```
$longer = $notes->insert(' Tell the team.')
echo $longer.text->lines()->last()        // 'Ship on Friday. Tell the team.' because without at: the text goes at the end
````

## ->pages()

`->pages()` gives how many pages the Markdown fills once it is rendered as a PDF. Use it to keep a handout to one page before printing it:

````kscript
import KScript.Document

$handout = ```markdown
# Fire drill

Leave by the nearest exit and meet in the car park.
```
echo $handout->pages()        // 1 because a heading and one line fit on a page
````

## ->replace()

`->replace(search, replacement)` gives a copy with every match of the text replaced in the source. The search is plain text, not a pattern. It suits small templates, such as putting a date into a notice:

````kscript
import KScript.Document

$notice = ```markdown
# Closed on DAY

We're closed on DAY for stocktaking.
```
$filled = $notice->replace('DAY', 'Monday')
echo $filled.text->lines()->first()       // '# Closed on Monday' because every DAY was replaced
echo $filled.text->contains('DAY')        // false because none are left
````

## ->save()

`->save(path, as?)` writes it to a file. The file's ending picks the format: `.md` keeps the source as it is, and `.pdf`, `.docx`, `.tex` or `.html` renders it. Without an ending, `as:` picks the format, and with neither it is saved as `.md`:

````kscript
import KScript.Document
import KScript.IO

$notes = ```markdown
# Launch notes

Ship on Friday.
```
$notes->save('notes')
$notes->save('notes.pdf')
echo @exists('notes.md')                          // true because with no ending it is saved as Markdown
echo @read_text('notes.md')->starts_with('# Launch')  // true because .md keeps the source as written
echo @exists('notes.pdf')                         // true because .pdf rendered it
````

## ->words()

`->words()` gives how many words the text has, without counting the Markdown marks, maths or code. Use it for a word limit or a reading time:

````kscript
import KScript.Document

$post = ```markdown
# Why bees matter

Bees *pollinate* our crops.
```
echo $post->words()       // 7 because the heading has three words and the line has four
````
