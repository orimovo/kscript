# Bools

A bool is `true` or `false`: whether a box is ticked, whether an order has shipped, whether a test passed. `not`, `and` and `or` combine them, and every value is truthy or not when an `if` asks. The method below is for the end of a chain, where `not` in front would read badly.

## ->not()

`->not()` gives the opposite bool: `false` for `true` and `true` for `false`. It is the same as `not` in front, but reads left to right at the end of a chain, such as after a method that answers true or false:

```kscript
echo true->not()                         // false because not true is false
echo []->is_empty()->not()               // false because the list is empty, so not empty is false
echo 'tea'->contains('x')->not()         // true because tea has no x in it
```
