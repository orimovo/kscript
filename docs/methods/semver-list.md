# Lists of versions

A `semver[]` is a list of versions, such as the releases of a package. It has every list method, and `->max()` and `->sort()` order the versions the way releases are ordered. It adds `->latest()`, which leaves prereleases out.

## ->latest()

`->latest()` gives the highest release, leaving out prereleases such as `-beta.2` and `-rc.1`, or `null` when there is no release at all. It is the version you'd offer someone to install; `->max()` includes prereleases:

```kscript
$releases: semver[] = ['1.0.0', '1.1.0-rc.1', '1.0.10']
echo $releases->latest()     // '1.0.10' because 1.1.0-rc.1 is a prerelease, and 1.0.10 comes after 1.0.0
echo $releases->max()        // '1.1.0-rc.1' because ->max() counts prereleases too
```
