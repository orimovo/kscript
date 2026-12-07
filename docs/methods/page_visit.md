# Page visits

A page visit is a page of your app opened the way a browser opens it, for a test. `@visit(path)` from `KScript.Web` renders it as `kscript serve` would: your routes first, then the file pages under `serve.root`. Its live handlers then run on the server as they would in a browser, so a test can fill in a form, click a button and check what the page says next. Its fields are `.text` (the words on the page), `.html`, `.path` (where it ended up, after redirects) and `.status`. Each method gives the page back, so steps chain. [Testing pages](../testing.md#pages) shows it in a test file.

The examples here visit this small project. `kscript.json` serves its folder:

```json file=kscript.json
{ "serve": { "root": "." } }
```

`index.html` is the home page, with one live block on it:

```html file=index.html
<!doctype html>
<html>
  <body>
    <newsletter-signup live-id="signup" />
  </body>
</html>
```

`_components/newsletter-signup.kscript` is the block: a form to sign up, a box for a weekly digest, a like button, a search box and a task that is marked done once someone signs up:

````kscript file=_components/newsletter-signup.kscript
import KScript.Web

type NewsletterSignup extends Component {
  email: string = ''
  weekly: bool = false
  likes: int = 0
  signed_up: bool = false
  searched: bool = false

  fn render() => ```html
    <form @on-submit(set: $signed_up, to: true)>
      <input @bind($email) placeholder="Email">
      <button>Sign up</button>
    </form>
    <p @if($signed_up)>Check {$email} for a link</p>
    <label><input type="checkbox" @on-change(toggle: $weekly)> Weekly digest</label>
    <p @if($weekly)>You'll get one email a week</p>
    <button type="button" @on-click(increment: $likes)>Like</button>
    <p>Likes: {$likes}</p>
    <input placeholder="Search" @on-keydown(set: $searched, to: true, key: enter)>
    <p @if($searched)>Searching</p>
    <span @class(done: $signed_up)>Sign up for news</span>
    ```
}
````

## ->change()

`->change(text)` runs the on-change handler of the input whose `<label>` has this text, such as a checkbox or a select, and redraws its block. Use it to test a setting that takes effect as soon as it is ticked:

```kscript
import KScript.Web

$page = @visit('/')
echo $page.text->contains('one email a week')         // false because the box starts unticked
$page = $page->change('Weekly digest')
echo $page.text->contains('one email a week')         // true because ticking the box ran its on-change handler
```

## ->classes()

`->classes(text)` gives the classes of the first element whose own text is this. Use it to check how something looks without matching the whole HTML, such as a task struck through once it is done:

```kscript
import KScript.Web

$page = @visit('/')
echo $page->classes('Sign up for news')                   // [] because nothing has been signed up for yet
$page = $page->fill('email', 'ann@example.com')->submit()
echo $page->classes('Sign up for news')                   // ['done'] because @class added done after signing up
```

## ->click()

`->click(text)` runs the live on-click handler of the button or link with this text (or `aria-label` or `title`) and redraws its block. It gives the page back, so clicks chain, as a person clicking twice:

```kscript
import KScript.Web

$page = @visit('/')->click('Like')->click('Like')
echo $page.text->contains('Likes: 2')     // true because each click ran the handler once
```

## ->fill()

`->fill(field, value)` types a value into the input bound to this field (`@bind($email)` is the field `email`), and the value is sent with the next click or submit. On a plain HTML form, the field is the input's `name`:

```kscript
import KScript.Web

$page = @visit('/')->fill('email', 'ann@example.com')->submit('Sign up')
echo $page.text->contains('Check ann@example.com')    // true because the typed address was sent with the form
```

## ->press()

`->press(key, in?)` presses a key on an element with an on-keydown handler: the one with this text, label or placeholder when `in:` names it. Keys are names such as `'enter'` and `'escape'`, or a list for a combination, such as `['ctrl', 's']`:

```kscript
import KScript.Web

$page = @visit('/')->press('enter', in: 'Search')
echo $page.text->contains('Searching')        // true because enter is the key the handler waits for
```

## ->submit()

`->submit(text?)` runs the on-submit handler of the form, the one with a button with this text when the page has several, and redraws its block. On a plain HTML form, it sends the form as a browser does and follows redirects, so `.path` is where the browser would land:

```kscript
import KScript.Web

$page = @visit('/')->fill('email', 'joan@example.com')->submit()
echo $page.text->contains('Check joan@example.com for a link')    // true because the form's handler ran
echo $page.status                                                 // 200 because the page drew without an error
```
