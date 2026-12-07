# Documents

A document is writing you can save as a PDF, a Word file, HTML, Markdown or LaTeX from one source, such as an invoice, a report or a letter. `@document(source)` from `KScript.Document` makes one from Markdown text, and a `document { }` block builds one from parts such as headings, tables and maths. Its methods search and change the source, count words and pages, and save it. [Documents](../documents.md) covers the parts and the formats.

Methods that change a document give a new one and leave the first alone.

## ->bytes()

`->bytes(as:)` renders the document as `pdf`, `docx` or `html` and gives the file's bytes as a base64 value, without saving a file. Use it to send a document straight from a route, such as `@response($invoice->bytes(as: pdf), type: 'application/pdf')`, or to attach it to an email:

```kscript
import KScript.Document

$invoice = @document('# Invoice 1042')
$pdf = $invoice->bytes(as: pdf)
echo $pdf->type()                 // 'base64' because the file's bytes come as a base64 value
echo $pdf->decode()->starts_with('%PDF')      // true because every PDF file starts with %PDF
```

## ->find()

`->find(text)` gives where text first appears in the document's source, counting from 0, or -1 when it isn't there. Use it to check a document says something before sending it, or to find a place for [`->insert()`](#-insert):

```kscript
import KScript.Document

$invoice = @document('# Invoice 1042')
echo $invoice->find('Invoice')        // 2 because the source starts with '# ' and then Invoice
echo $invoice->find('Refund')         // -1 because the source doesn't say Refund
```

## ->insert()

`->insert(content, at?)` gives a document with text added at a position in its source, counting from 0, or at the end without one. The content can be plain text or source in the document's own format, such as more Markdown:

```kscript
import KScript.Document

$invoice = @document('# Invoice')
echo $invoice->insert(' 1042')->convert(to: markdown)             // '# Invoice 1042' because without at: it goes at the end
echo $invoice->insert('Draft ', at: 2)->convert(to: markdown)     // '# Draft Invoice' because at: 2 is just after '# '
```

## ->pages()

`->pages()` gives how many pages the document has once it is rendered as a PDF, with its page size and margins. Use it to keep a report to a page limit, or to number the pages of a printed pack:

```kscript
import KScript.Document

$letter = @document('# Dear Ann')
echo $letter->pages()     // 1 because a heading alone fits on one page
```

## ->replace()

`->replace(search, replacement)` gives a document with every match of the text replaced in its source. The search is plain text, not a pattern. It suits filling in a template, such as putting a customer's name into a letter:

```kscript
import KScript.Document

$letter = @document('# Dear NAME')
echo $letter->replace('NAME', 'Ann')->convert(to: markdown)       // '# Dear Ann' because NAME was replaced
```

## ->save()

`->save(path, as?)` writes the document to a file. The file's ending picks the format: `.pdf`, `.docx`, `.html`, `.md` or `.tex`. Without an ending, `as:` gives the format and the ending is added for you:

```kscript
import KScript.Document
import KScript.IO

$invoice = @document('# Invoice 1042')
$invoice->save('invoice.pdf')
$invoice->save('invoice', as: docx)
echo @exists('invoice.pdf')       // true because the .pdf ending made a PDF
echo @exists('invoice.docx')      // true because as: docx added the .docx ending
```

## ->words()

`->words()` gives how many words the document's text has, without counting maths or code. Use it for word limits, such as an essay that may be 2000 words, or to show a reading time:

```kscript
import KScript.Document

$essay = @document('# Why bees matter')
echo $essay->words()      // 3 because the heading has three words
```
