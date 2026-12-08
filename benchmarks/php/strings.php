<?php
$text = '';
for ($i = 0; $i < 200000; $i++) $text .= 'word' . ($i % 100) . ' ';
$words = explode(' ', trim($text));
$letters = 0;
foreach ($words as $w) $letters += strlen($w);
echo count($words), ' ', $letters, ' ', str_contains(strtoupper($text), 'WORD99') ? 'true' : 'false', "\n";
