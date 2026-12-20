<?php
require_once __DIR__ . '/common.php';
unset($_SESSION['dev_uid']);
header('Location: login.php');
exit;
