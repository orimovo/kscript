<?php
$numbers = range(0, 999999);
$sum = $count = 0;
foreach ($numbers as $n) {
    if ($n <= 10) continue;
    $sum += $n * 2;
    if (++$count === 5) break;
}
echo $sum, "\n";
