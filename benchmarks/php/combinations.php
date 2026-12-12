<?php
$numbers = range(0, 1499);
foreach ($numbers as $i => $a) {
    for ($j = $i + 1; $j < count($numbers); $j++) {
        $b = $numbers[$j];
        if ($a + $b === 2997) {
            echo $a, ' ', $b, "\n";
            break 2;
        }
    }
}
