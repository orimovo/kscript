<?php
$counts = [];
for ($i = 0; $i < 500000; $i++) { $k = 'k' . ($i % 50000); $counts[$k] = ($counts[$k] ?? 0) + 1; }
$found = 0;
for ($i = 0; $i < 500000; $i++) $found += $counts['k' . ($i % 50000)];
echo count($counts), ' ', $found, "\n";
