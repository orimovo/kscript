# IP addresses

An `ip` value is an IPv4 or IPv6 address, such as `'192.168.0.12'` or `'2001:db8::1'`. Declaring a value as `ip` checks it when it is set. Its fields say what kind of address it is, such as `.is_private` and `.is_loopback`.

## ->in()

`->in(block)` is true when the address is inside a block of addresses written as CIDR, such as `'10.0.0.0/8'`. Use it to let in requests only from an office network, or to block a range:

```kscript
$visitor: ip = '192.168.0.12'
echo $visitor->in('192.168.0.0/16')    // true because every address starting 192.168. is in that block
echo $visitor->in('10.0.0.0/8')        // false because it doesn't start with 10.
```

A `cidr` value asks the same the other way round: [`->contains()`](cidr.md#-contains).
