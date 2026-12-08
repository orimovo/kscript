<?php
// The same three pages as benchmarks/web/kscript, as one front controller behind
// nginx and PHP-FPM (opcache on), the way PHP sites are usually hosted.
$path = parse_url($_SERVER['REQUEST_URI'], PHP_URL_PATH);

if ($path === '/hello') {
    header('Content-Type: text/html; charset=utf-8');
    echo 'Hello, world!';
    return;
}

if (preg_match('#^/api/users/(\d+)$#', $path, $m)) {
    $id = (int) $m[1];
    header('Content-Type: application/json');
    echo json_encode(['id' => $id, 'name' => "User $id", 'email' => "user$id@example.com", 'roles' => ['admin', 'editor', 'viewer'], 'active' => true]);
    return;
}

if ($path === '/page') {
    $items = [];
    for ($n = 1; $n <= 100; $n++) $items[] = ['id' => $n, 'name' => "Item $n"];
    header('Content-Type: text/html; charset=utf-8');
    ?>
<!doctype html>
<html lang="en">
  <head>
    <meta charset="utf-8">
    <title>Items</title>
  </head>
  <body>
    <ul>
<?php foreach ($items as $item): ?>
      <li><?= htmlspecialchars($item['id']) ?>: <?= htmlspecialchars($item['name']) ?></li>
<?php endforeach ?>
    </ul>
  </body>
</html>
<?php
    return;
}

http_response_code(404);
echo 'Not found';
