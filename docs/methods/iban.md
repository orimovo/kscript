# IBANs

An `iban` is an international bank account number, such as `GB82 WEST 1234 5698 7654 32`. Declaring a value as `iban` checks its country, length and check digits when it is set, so a mistyped number is caught before money goes to the wrong account. It is stored without spaces.

## ->formatted()

`->formatted()` gives the IBAN in groups of four, the way it is printed on statements and invoices, so a person can read it back and check it:

```kscript
$account: iban = 'gb82west12345698765432'
echo $account->formatted()        // 'GB82 WEST 1234 5698 7654 32' because it is printed in upper case, in groups of four
echo $account                     // 'GB82WEST12345698765432' because the value itself is kept without spaces
```
