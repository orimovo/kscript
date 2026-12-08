# Colours

A `color` is a colour, written as hex (`'#ff8800'`), as a CSS colour (`'rgb(255 136 0)'`) or by name (`'orange'`). Declaring a value as `color` checks it when it is set, and its methods make lighter and darker shades, mix colours and check that text will be readable on a background. Stylesheets use the same values: see [Stylesheets](../stylesheets.md).

## ->contrast_ratio()

`->contrast_ratio(other)` gives the WCAG contrast ratio between the two colours, from 1 (the same) to 21 (black on white). Body text needs 4.5 or more to be readable, and large text 3 or more, so check it before you put text on a brand colour:

```kscript
$brand: color = '#ff8800'
echo $brand->contrast_ratio('white')->round(2)   // 2.39 because orange on white is too pale for body text
echo $brand->contrast_ratio('black')->round(2)   // 8.77 because black text on orange is easy to read
```

## ->css()

`->css()` gives the colour in its CSS form: `#rrggbb`, or `rgb(r g b / a)` when it is partly transparent. Use it to put a colour into a style attribute or a stylesheet you write yourself:

```kscript
$brand: color = 'orange'
echo $brand->css()                     // '#ffa500' because that is orange in hex
$shadow: color = 'rgb(0 0 0 / 0.5)'
echo $shadow->css()                    // 'rgb(0 0 0 / 0.5)' because it is half transparent, so hex can't hold it
```

## ->darken()

`->darken(amount?)` mixes the colour with black: an amount of 0.2 (the default) goes a fifth of the way, and 1 gives black. Use it for a button's hover or pressed colour:

```kscript
$brand: color = '#ff8800'
echo $brand->darken()->hex()          // '#cc6d00' because a fifth of the way to black
echo $brand->darken(1)->hex()         // '#000000' because all the way is black
```

## ->hex()

`->hex()` gives the colour as `#rrggbb`, without any transparency. Use it where only hex is accepted, such as an email's HTML or a chart library:

```kscript
$brand: color = 'orange'
echo $brand->hex()                       // '#ffa500' because that is orange in hex
$glass: color = 'rgb(255 0 0 / 0.5)'
echo $glass->hex()                       // '#ff0000' because hex leaves out the transparency
```

## ->lighten()

`->lighten(amount?)` mixes the colour with white: an amount of 0.2 (the default) goes a fifth of the way, and 1 gives white. Use it for backgrounds and borders that go with a brand colour:

```kscript
$brand: color = '#ff8800'
echo $brand->lighten(0.5)->hex()      // '#ffc480' because halfway to white
echo $brand->lighten(1)->hex()        // '#ffffff' because all the way is white
```

## ->mix()

`->mix(other, amount?)` gives the colour part of the way to another: an amount of 0.5 (the default) is halfway, 0 is this colour and 1 the other. Use it to make the shades between two brand colours:

```kscript
$red: color = '#ff0000'
echo $red->mix('blue')->hex()          // '#800080' because halfway between red and blue is purple
echo $red->mix('blue', 0)->hex()       // '#ff0000' because 0 stays at red
```

## ->rgb()

`->rgb()` gives the colour's parts as `{ r, g, b, a }`: red, green and blue from 0 to 255, and alpha (how solid it is) from 0 to 1. Use it when another tool wants the numbers:

```kscript
$brand: color = '#ff8800'
echo $brand->rgb()        // { r: 255, g: 136, b: 0, a: 1 } because ff is 255, 88 is 136 and it is fully solid
echo $brand->rgb().g      // 136 because 88 in hex is 136
```
