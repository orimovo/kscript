<?php
$limit = 2000000;
$composite = [];
for ($i = 0; $i <= $limit; $i++) $composite[] = false;
$count = 0;
for ($i = 2; $i <= $limit; $i++) {
  if ($composite[$i]) continue;
  $count++;
  for ($j = $i * $i; $j <= $limit; $j += $i) $composite[$j] = true;
}
echo $count, "\n";
