<?php
if (session_status() === PHP_SESSION_NONE) session_start();
require_once __DIR__ . '/../lib/db.php';
require_once __DIR__ . '/../lib/auth.php';
auth_require_login();

// 删除
if (isset($_GET['delete'])) {
    $id = (int)$_GET['delete'];
    $pdo->prepare('DELETE FROM releases WHERE id = ?')->execute([$id]);
    header('Location: dashboard.php');
    exit;
}

// 新增
if ($_SERVER['REQUEST_METHOD'] === 'POST') {
    $version   = trim((string)($_POST['version'] ?? ''));
    $changelog = (string)($_POST['changelog'] ?? '');
    $url       = trim((string)($_POST['download_url'] ?? ''));
    $mandatory = !empty($_POST['mandatory']) ? 1 : 0;
    $published = !empty($_POST['published']) ? 1 : 0;

    if ($version === '') {
        header('Location: dashboard.php?err=1');
        exit;
    }

    $pdo->prepare(
        'INSERT INTO releases (version, changelog, download_url, mandatory, published)
         VALUES (?, ?, ?, ?, ?)'
    )->execute([$version, $changelog, $url, $mandatory, $published]);

    header('Location: dashboard.php?ok=1');
    exit;
}

header('Location: dashboard.php');
