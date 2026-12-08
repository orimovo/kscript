<?php
$people = [];
for ($i = 0; $i < 100000; $i++) $people[] = ['id' => $i, 'name' => "person $i", 'tags' => ['a', 'b'], 'score' => $i * 3];
$text = json_encode($people);
$back = json_decode($text, true);
$total = 0;
foreach ($back as $p) $total += $p['score'];
echo strlen($text), ' ', count($back), ' ', $total, "\n";
