开发者镜像（DeveloperDiskImage）放置说明
========================================

截图服务属于开发者服务：设备上没挂载与系统版本一致的开发者镜像时，
lockdownd 会直接拒绝启动，客户端拿到的就是 -256。
所以需要把每个系统版本的镜像准备好，按「大版本目录 + 小版本压缩包」放。

目录结构
--------

    dl/devimages/iOS8/8.0.zip
    dl/devimages/iOS8/8.3.zip
    dl/devimages/iOS9/9.3.zip
    dl/devimages/iOS14/14.6.zip

每个 zip 里是一个同名目录，目录里是 dmg 与签名：

    8.3.zip
      └ 8.3/
          ├ DeveloperDiskImage.dmg
          └ DeveloperDiskImage.dmg.signature

版本号必须和设备报告的 ProductVersion 一致（8.3 而不是 8.3.0）。
客户端不读目录名，只认 index.json 里写的版本；index.json 由后台扫描生成。

同一版本有多个构建时，构建号要写上
----------------------------------

iOS 13.3 有两个构建：17C50（通用）与 17C54（随 iPhone 11 系列补发）。
两者的开发者镜像不是同一个文件，签名也只认自己那个构建，混用一定 ImageMountFailed。
这种包在文件名后面加括号写构建号：

    13.3(17C54).zip

包内目录写 13.3 或 13.3(17C54) 都行：后台会把「目录给版本号、包名给构建号」
两处拼起来，识别成 13.3(17C54)。已经识别成不带构建号的，也可以在后台那一行
手工改成 13.3(17C54) 并保存。

只有存在多个构建的版本才需要这么写；其余版本保持 8.3.zip 这种就不必加括号。

index.json
----------

客户端先拉这个文件，按里面的清单挑版本、再去下对应的 zip：

    {
      "updated": "2026-11-17 18:30:00",
      "count": 2,
      "images": [
        {"version": "8.3",  "file": "iOS8/8.3.zip",  "size": 12345678},
        {"version": "14.6", "file": "iOS14/14.6.zip", "size": 23456789}
      ]
    }

不要手写这个文件：登录后台 →「开发者镜像」，页面会扫描目录、自动从
包内目录名（认不出再看文件名）识别版本，识别不对可以直接改，
点「保存并生成 index.json」落盘。人工改过的值存在同目录的 overrides.json。

加了一个新包：传上来，刷新后台那一页，点一次保存即可。
版本不符的包（缺 dmg、缺签名）不会被写进 index.json，页面会标出来。

客户端怎么挑版本
----------------

设备报 14.5.1：先找 14.5.1，没有就找 14.5，再没有就取 14.4、14.3 里最高的。
设备报 14.7：没有 14.7 就取 14.6。
设备报 13.3（17C54）：先在 13.3 里找构建号 17C54 的那份；服务器只有 13.3(17C50)
时不会拿它顶替 —— 构建不对一定挂不上，会继续往 13.2 这类更低版本找。
只往低取、不往高取：旧系统挂不上新系统的镜像，取高的只会换来 ImageMountFailed。
大版本不同（设备 8.3、服务器只有 14.x）一律不匹配，直接告诉用户没有。

文件从哪来
----------

Xcode 里有：/Applications/Xcode.app/Contents/Developer/Platforms/iPhoneOS.platform/
             DeviceSupport/<版本>/DeveloperDiskImage.dmg(+.signature)

公开整理好的合集（第三方仓库，仅供测试）：
    https://github.com/haikieu/xcode-developer-disk-image-all-platforms
    https://gitee.com/ios_shen/iOSDeviceSupport

iOS 17 及以后 Apple 已移除截图服务，放不放镜像都没用，只能走越狱插件的 VNC。

权限
----

后台要写 index.json / overrides.json，这个目录得让 Web 进程可写：

    chown -R www-data:www-data /opt/imag/Server/php/dl/devimages
    chmod -R 775 /opt/imag/Server/php/dl/devimages

只读也能用：手改 index.json 后客户端照样能下载，只是后台保存会报错。

nginx
-----

站点 root 就是 Server/php，这个目录原样传上去即可，对外地址：
    http://<host>:8090/dl/devimages/index.json
    http://<host>:8090/dl/devimages/iOS8/8.3.zip

不用改 nginx 配置：try_files 命中静态文件会直接返回，不会走 PHP。
