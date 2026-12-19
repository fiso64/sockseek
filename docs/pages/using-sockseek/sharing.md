# Sharing

1. Add the folders you want to share under **System → Settings → Sharing and Uploads**.
2. Check **System → Shares** to see what other users can browse.

Sockseek scans the folders after each change to these settings. Until the scan finishes, other users see the previous list, but cannot download files that are no longer shared.

With Docker, use the path inside the container, such as `/shares`.

Other users see a shared folder under its own name. To give it another name, put the name in brackets before the path: `[Music]/srv/media/music`.

To hide part of a shared folder, add it to the excluded folders. To hide files by name, add a pattern to the share filter, for example `\.(jpg|png)$` for images.

Sockseek rescans once a day. To share new files sooner, choose **Rescan shares** on the System page, or set a shorter rescan interval such as `1h`. Each scan opens every shared file, which wakes sleeping drives; set the interval to `off` to scan only at startup and on request.

If a shared folder is missing or empty during a scan, such as on an unmounted drive, its files stay listed and the sharing status reports it. To stop listing them, remove the folder from your shares.

## Uploads

By default, Sockseek uploads to 10 users at once, with no speed limit. Change both on the same settings tab. You can also block users or IP addresses from downloading from you.

If other users can't connect to you, you can only upload to those who accept connections themselves. See [ports and connectivity](./daemon.md#ports-and-connectivity).
