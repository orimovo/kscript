# Hex numbers

A `hex` value is a number written in hexadecimal, such as `'ff'` or `'0xFF80'`, the way colours, memory addresses and some IDs are written. Declaring a value as `hex` checks the digits when it is set.

## ->to_number()

`->to_number()` gives the value as an ordinary number. Use it when hex comes in from a file or an API and you need to compare or do sums with it:

```kscript
$flag: hex = '0xFF80'
echo $flag->to_number()            // 65408 because FF80 in hex is 65408
$small: hex = 'ff'
echo $small->to_number() + 1       // 256 because ff is 255
```
