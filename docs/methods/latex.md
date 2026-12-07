# LaTeX values

A latex value is LaTeX source written in a ```` ```latex ```` fence, the way papers with a lot of maths are often written. It needs no import to make; `.text` is its source. Import `KScript.Document` for the methods here, which search and change the source, count its words and pages, and save it. KScript reads the LaTeX a document part reads (sections, paragraphs, lists, maths, quotes, figures and the usual text commands), so it can render it as PDF, Word, Markdown or HTML without a LaTeX engine. [Documents from source](../documents.md#documents-from-source) shows it beside Markdown.

Methods that change it give a new value and leave the first alone.

## ->find()

`->find(text)` gives where text first appears in the source, counting from 0, or -1 when it isn't there. The source includes the commands, such as `\section*{`, so a position from `->find()` is the right one for [`->insert()`](#-insert):

````kscript
import KScript.Document

$paper = ```latex
\section*{Results}
Bees visited 40 flowers.
```
echo $paper->find('Results')      // 10 because \section*{ is the ten characters before it
echo $paper->find('wasps')        // -1 because the paper doesn't mention wasps
````

## ->insert()

`->insert(content, at?)` gives a copy with text or more LaTeX added at a position in the source, counting from 0, or at the end without one. Use it to add a closing sentence or a new section to a paper kept in a file:

````kscript
import KScript.Document

$paper = ```latex
\section*{Results}
Bees visited 40 flowers.
```
$longer = $paper->insert(' Most were clover.')
echo $longer.text->lines()->last()        // 'Bees visited 40 flowers. Most were clover.' because without at: it goes at the end
````

## ->pages()

`->pages()` gives how many pages the LaTeX fills once it is rendered as a PDF. Use it to check a paper fits a journal's page limit:

````kscript
import KScript.Document

$abstract = ```latex
\section*{Abstract}
We counted bees in \emph{three} gardens.
```
echo $abstract->pages()       // 1 because a heading and one line fit on a page
````

## ->replace()

`->replace(search, replacement)` gives a copy with every match of the text replaced in the source. The search is plain text, not a pattern, so commands can be part of it. It suits changing a word throughout a paper, or filling in a template:

````kscript
import KScript.Document

$paper = ```latex
\section*{Draft}
This draft counts bees.
```
$final = $paper->replace('Draft', 'Final')
echo $final.text->lines()->first()        // '\section*{Final}' because the match is exact, so draft in lower case stays
````

## ->save()

`->save(path, as?)` writes it to a file. The file's ending picks the format: `.tex` keeps the LaTeX as written, for a LaTeX engine such as pdflatex, and `.pdf`, `.docx`, `.md` or `.html` renders it. Without an ending, `as:` picks the format, and with neither it is saved as `.tex`:

````kscript
import KScript.Document
import KScript.IO

$paper = ```latex
\section*{Results}
Bees visited 40 flowers.
```
$paper->save('paper')
$paper->save('paper.docx')
echo @exists('paper.tex')         // true because with no ending it is saved as LaTeX
echo @exists('paper.docx')        // true because .docx rendered it as a Word file
````

## ->words()

`->words()` gives how many words the text has, without counting commands, maths or code. Use it for an abstract's word limit:

````kscript
import KScript.Document

$abstract = ```latex
\section*{Abstract}
We counted \emph{bees} where $n = 40$.
```
echo $abstract->words()       // 5 because the maths and the commands aren't words
````
