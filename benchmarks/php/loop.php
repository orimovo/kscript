<?php
$total = 0;
for ($i = 0; $i < 10000000; $i++) $total += ($i * $i) % 7;
echo $total, "\n";
