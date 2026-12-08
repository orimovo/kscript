<?php
$numbers = [];
for ($i = 0; $i < 1000000; $i++) $numbers[] = $i;
$evens = array_map(fn($n) => $n * 3, array_filter($numbers, fn($n) => $n % 2 === 0));
echo count($numbers), ' ', array_sum($evens), ' ', max($numbers), "\n";
