# Phone numbers

A `phone` value is a phone number in international form, such as `'+44 7700 900123'`. Declaring a value as `phone` checks it when it is set and keeps it in one form, so the same number typed two ways compares as equal.

## ->tel()

`->tel()` gives a `tel:` link for the number, the address a link needs so a phone dials it when tapped. Spaces are dropped, because a link can't hold them:

```kscript
$office: phone = '+44 7700 900123'
echo $office->tel()       // 'tel:+447700900123' because a tel: link is the number without spaces
```
