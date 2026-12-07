# Versions

A `semver` value is a semantic version such as `1.4.2` or `2.0.0-beta.1`: a major, minor and patch number, with an optional prerelease after a dash. Declaring a value as `semver` checks it when it is set, and versions then compare the way releases do, so `1.10.0` comes after `1.9.0` (where text would put it first). Its fields are `.major`, `.minor`, `.patch` and `.prerelease`.

## ->bump()

`->bump(part)` gives the next version: `'major'` for a change that breaks things, `'minor'` for a new feature and `'patch'` for a fix. The numbers after the part go back to 0, and a prerelease is dropped, so bumping the patch of a beta releases it:

```kscript
$current: semver = '1.4.2-beta.1'
echo $current->bump('minor')     // '1.5.0' because minor goes up, patch goes back to 0 and the beta is dropped
echo $current->bump('major')     // '2.0.0' because a major bump resets minor and patch
echo $current->bump('patch')     // '1.4.2' because a beta of 1.4.2 is finished by releasing 1.4.2 itself
```

## ->compare()

`->compare(other)` gives `-1`, `0` or `1` as this version comes before, with or after the other. A prerelease comes before its release, and build metadata after a `+` is ignored. Use it in a sort or to tell someone their version is out of date:

```kscript
$installed: semver = '1.4.2-beta.1'
echo $installed->compare('1.4.2')     // -1 because a beta comes before the release
echo $installed->compare('1.3.9')     // 1 because 1.4 comes after 1.3
```

## ->satisfies()

`->satisfies(range)` is true when the version is inside a range, written the way package managers write them: `^1.2.0` (any 1.x from 1.2.0), `~1.2` (any 1.2.x), `>=1.0.0 <2.0.0`, `1.x`, or several joined with `||`:

```kscript
$installed: semver = '1.4.2'
echo $installed->satisfies('^1.2.0')         // true because ^1.2.0 allows any 1.x from 1.2.0
echo $installed->satisfies('~1.2')           // false because ~1.2 only allows 1.2.x
echo $installed->satisfies('<1.0.0 || 1.x')  // true because the second range allows it
```
