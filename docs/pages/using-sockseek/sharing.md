# Sharing

1. Add the folders you want to share under **System → Settings → Sharing and Uploads**.
2. Choose **Rescan shares** on the System page.
3. Check **System → Shares** to see what other users can browse.

The folders must be on the machine Sockseek runs on. With Docker, use the path inside the container, such as `/shares`.

Other users see a shared folder under its own name. To give it another name, put the name in brackets before the path: `[Music]/srv/media/music`.

To hide part of a shared folder, add it to the excluded folders. To hide files by name, add a pattern to the share filter, for example `\.(jpg|png)$` for images.

Sockseek doesn't notice new files by itself, so rescan after adding music, or set a rescan interval such as `12h`.

## Uploads

By default, Sockseek uploads to 10 users at once, with no speed limit. Change both on the same settings tab. You can also block users or IP addresses from downloading from you.

If other users can't connect to you, you can only upload to those who accept connections themselves. See [ports and connectivity](./daemon.md#ports-and-connectivity).
