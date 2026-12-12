<?php
$numbers = range(0, 999999);
$sum = 0;
foreach ($numbers as $n) {
    if ($n % 2 === 0) $sum += $n * 3;
}
echo $sum, "\n";
