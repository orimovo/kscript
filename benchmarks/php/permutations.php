<?php
$numbers = range(0, 104);
foreach ($numbers as $a) {
    foreach ($numbers as $b) {
        if ($a === $b) continue;
        foreach ($numbers as $c) {
            if ($c === $a || $c === $b) continue;
            if (3 * $a + 2 * $b + $c === 620) {
                echo $a, ' ', $b, ' ', $c, "\n";
                break 3;
            }
        }
    }
}
