<?php
/**
 * 极简后台鉴权：单管理员，密码来自 ADMIN_PASSWORD。
 * 登录态存于 PHP session。仅后台页面引用，公开 API 不引用本文件。
 */
function auth_require_login(): void
{
    if (session_status() === PHP_SESSION_NONE) session_start();
    if (empty($_SESSION['admin'])) {
        header('Location: login.php');
        exit;
    }
}

function auth_logged_in(): bool
{
    if (session_status() === PHP_SESSION_NONE) session_start();
    return !empty($_SESSION['admin']);
}
