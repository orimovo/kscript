# Address blocks

A `cidr` value is a block of IP addresses written as an address and a prefix length, such as `10.0.0.0/8` (every address that starts `10.`) or `192.168.1.0/24`. It is how firewalls and allow lists name a network. Declaring a value as `cidr` checks it when it is set.

## ->contains()

`->contains(address)` is true when the address is inside the block. Use it to allow requests only from an office network, or to spot private addresses:

```kscript
$office: cidr = '10.0.0.0/8'
echo $office->contains('10.20.30.40')     // true because every address starting 10. is in a /8 block
echo $office->contains('192.168.0.1')     // false because it starts with 192, not 10
```

An `ip` value asks the same the other way round: [`->in()`](ip.md#-in).
