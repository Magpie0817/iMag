FROM php:8.2-apache

# 启用 PDO MySQL 扩展
RUN docker-php-ext-install pdo pdo_mysql

# 云验机最多 8 张 × 2 MB，base64 后请求体约 22 MB：
# 默认 memory_limit 128M 在 json_decode 时容易触顶，这里放宽到 256M
RUN printf 'memory_limit=256M\npost_max_size=32M\nupload_max_filesize=32M\n' \
    > /usr/local/etc/php/conf.d/imag.ini

# 启用 rewrite 模块，并把无扩展名的接口路径（/api/update 等）内部重写到对应的 .php 文件，
# 这样客户端按“无扩展名”约定调用接口也能命中真实脚本（无需改客户端 / 重编 App）。
COPY apache-rewrite.conf /etc/apache2/conf-available/apache-rewrite.conf
RUN a2enmod rewrite && a2enconf apache-rewrite

# Apache 默认文档根 /var/www/html，由 docker-compose 把本项目的 php/ 挂进去
EXPOSE 80
