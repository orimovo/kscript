<?php
$file = sys_get_temp_dir() . '/php-bench-files.txt';
$lines = [];
for ($i = 0; $i < 200000; $i++) $lines[] = "$i,line $i";
file_put_contents($file, implode("\n", $lines));
$total = 0;
foreach (explode("\n", file_get_contents($file)) as $line) $total += (int) explode(',', $line)[0];
unlink($file);
echo $total, "\n";
