# Settings

You can change settings under **Settings**, or in the [config file](./configuration.md). The [settings reference](../reference/options.md) describes each one.

Each setting has a name, such as `pref-format`, which this manual uses. Search for it under **Settings**, write `pref-format = flac` in the config file, or pass `--pref-format flac` on the command line.

Most changes apply right away. A few, such as your Soulseek account, need a restart, which the System page offers when needed.

## Settings page or config file

The Settings page saves its changes in `settings.conf`, in Sockseek's data directory. It never changes your config file. They apply to the daemon only: a one-shot download from the command line reads just the config file.

If both set the same setting, the Settings page wins. You can change that with `web-settings-policy` in the config file:

- `prefer-config`: the config file wins.
- `disabled`: settings can only be changed in the config file.

Settings with a lock can only be changed in the config file. They include the settings that control who can use Sockseek and the address it listens on, the folders it keeps its own data in, and anything given on the command line that started it.

## Profiles

A profile is a named group of settings, such as a `lossless` profile that prefers FLAC. Pick profiles in the profile menu when you search or download, or with `--profile` on the command line. Auto-profiles apply by themselves, for example to every YouTube playlist.

Profiles are written in the config file. See [configuration profiles](./configuration.md#configuration-profiles).
