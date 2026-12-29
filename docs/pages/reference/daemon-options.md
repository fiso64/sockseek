<!-- sockseek-help:start(daemon-cli) -->
# Daemon and remote CLI

```text
sockseek daemon --help          Start and configure the daemon
sockseek database --help        Maintain an offline database
sockseek auth --help            Manage credentials and API keys
sockseek chat --help            Read and send private messages
sockseek room --help            Join rooms and manage room messages and members
sockseek notifications --help   List notifications
sockseek notification --help    Mark notifications as read
sockseek share --help           Inspect and scan shared files
sockseek soulseek --help        Log the daemon in to or out of Soulseek
sockseek settings --help        Show and change daemon settings
sockseek transfers --help       List transfers and manage them in bulk
sockseek transfer --help        Cancel or remove an individual transfer
sockseek user --help            Show a peer's profile
sockseek wishlist --help        Manage wishlists that search for music in the background
```

<!-- sockseek-help-topic:start(remote) -->
## Remote CLI Options

```text
--remote <url>                  Connect to the daemon at this URL (required unless configured)
--remote-api-key-file <path>    Read the API key from a file (preferred)
--remote-api-key <key>          Supply the API key inline

--json                          Print chat, room, notification, share and transfer results as JSON
--limit <n>                     Maximum entries for chat, room, notification and transfer lists

--detach                        Submit a download, print its workflow ID and exit
--monitor                       Monitor all active workflows until interrupted
                                Supply an input to submit it and monitor all daemon work
```
<!-- sockseek-help-topic:end -->

<!-- sockseek-help:end -->

<!-- sockseek-help-topic:start(daemon-options) -->
## Daemon Options

```text
sockseek daemon                 Start the HTTP/SignalR daemon
--server-ip <ip>                IP/interface for the daemon HTTP API (default: 127.0.0.1)
--server-port <port>            Port for the daemon HTTP API (default: 5030)
--data-dir <path>               Directory for daemon data, including sockseek.db
--[no-]config-watch             Reload the daemon config file when it changes (default: on)
--stop-on-stdin-close           Stop the daemon when its standard input closes, for a parent
                                process that owns its lifetime
--index-relations               Also download which albums and tracks belong to which artist and
                                album. Needed to download artists. Downloads the full suggestion
                                index, also while suggestions are off. The relations add about
                                0.5 GB to download and 1.4 GB on disk.
--[no-]docs                     Serve the bundled manual at /docs/ (default: on)
--[no-]update-check             Ask GitHub daily whether a newer release exists (default: on)
```

## Interface

### Appearance

```text
--web-theme <theme>             Theme: flat (default), soft, 2009
--web-color-scheme <scheme>     Color scheme: dark (default), light, auto (follow the browser)
--[no-]web-file-type-labels     Show file type labels beside file names (default: on)
--web-sidebar-icons             Show icons beside the pages in the sidebar
```

### Behavior

```text
--web-default-search-mode <mode>
                                Default search mode: generic, track, album
                                (default), song-groups, album-groups
--web-default-sort <sort>       Default sort for search results: relevance (default), upload-speed,
                                queue-depth. Modes without that sort use relevance.
--[no-]web-search-completions   Suggest artists, albums and tracks while typing a music search
                                (default: on). Turning suggestions off deletes the downloaded
                                index.
--web-search-completion-index <index>
                                The suggestion index to download: standard, or full, which adds
                                rarely played music. Without it, the interface asks the first time
                                someone searches. The daemon keeps the index in
                                <data-dir>/search-completions and updates it from GitHub daily.
--web-search-completion-covers  Show album covers and artist pictures beside search
                                suggestions. The daemon fetches covers from Deezer, or from the
                                Cover Art Archive through Lidarr's image cache, and artist
                                pictures from Deezer, or from fanart.tv through Lidarr's metadata.
                                Album and artist names or IDs are sent to these services.
```

### Access

```text
--[no-]auth                     Require sign-in for the web interface and API (default: on).
                                --no-auth grants anonymous full access.
--allowed-hosts <names>         Domain names to accept with --no-auth, comma-separated. IP addresses
                                and local names, such as localhost, nas or nas.lan, always work.
                                Prefix with '+ ' to append one name.
--web-username <name>           Login name for the web interface (default: admin)
--web-password-file <path>      Web interface password file (required unless a hash or --no-auth is set)
--web-password-hash <hash>      Web interface password hash generated by sockseek auth hash-password
--web-session-lifetime <time>   Fixed session duration (default: 7.00:00:00)
--trusted-proxies <ips>         Forwarding proxy IPs, comma-separated (default: 127.0.0.1,::1).
                                Prefix with '+ ' to append one address.
--web-settings-policy <policy>  prefer-ui: settings changed in the interface or with sockseek settings
                                replace configured ones (default). prefer-config: they apply
                                only where the config file sets nothing. disabled: they are
                                ignored, and settings cannot be read or changed through the
                                interface or API.
--web-ui-dir <path>             Serve a custom web interface from this directory (requires restart)
```

## Sharing and Uploads

```text
--share <path|[name]path>       Share a folder and its subfolders with other Soulseek users.
                                They see it under its own name. To show another name, put it in
                                brackets before the path, as in [Music]/srv/media/music.
                                Hidden files and folders are not shared, nor are symlinks inside
                                the folder (the folder itself can be one).
                                Prefix with '+ ' to append.
--share-exclude <path>          Exclude a local directory and its contents from shares.
                                Prefix with '+ ' to append.
--share-filter <regex>          Don't share files and folders whose path, as other users see it,
                                matches this pattern (case-insensitive). For example, \.jpg$
                                matches all .jpg files, and \\Scans$ all folders named Scans.
                                Write \\ for the backslash between folders.
                                Prefix with '+ ' to append.
--[no-]share-scan-on-start      Scan configured shares when the daemon starts (default: on)
--share-rescan-interval <time>  Periodic rescan interval (for example 30m, 12h, or off;
                                default: 1d)
--share-search-result-limit <n> Max files sent per peer search reply (default: 500, 0 disables replies)

--upload-slots <num>            Maximum concurrent uploads (default: 10)
--upload-speed-limit-kib <n>    Aggregate upload limit in KiB/s (default: unlimited)
--upload-blocked-user <names>   Block these users' access to your shares. Separate names with commas.
                                Prefix with '+ ' to append one exact name.
--upload-blocked-ip <addresses> Block access to your shares from these comma-separated IP addresses.
                                Prefix with '+ ' to append one address.
```

## Chat

```text
--chat-room <names>             Join these rooms on connect. Separate names with commas.
                                Prefix with '+ ' to append one exact name.
--private-message-blocked-user <names>
                                Discard private messages from these users. Separate names with commas.
                                Prefix with '+ ' to append one exact name.
```

## Integrations

### Lidarr

```text
--lidarr-url <url>              Address of the Lidarr to find music for, such as
                                http://localhost:8686. Needs --lidarr-api-key.
--lidarr-api-key <key>          Lidarr's API key
--lidarr-api-key-file <path>    Read Lidarr's API key from a file
--lidarr-output-dir <path>      Download albums for Lidarr here (default: output-dir)
```

## History Retention

```text
--[no-]retention                Delete old history on the schedule below (default: on).
                                Off keeps all history.
--successful-job-retention-days <days|forever>
                                Successful job retention (default: forever)
--unsuccessful-job-retention-days <days|forever>
                                Failed, cancelled, and interrupted job retention (default: forever)
--transfer-retention-days <days|forever>
                                Transfer history, attempts and byte accounting retention (default: forever)
--search-result-retention-days <days|forever>
                                Raw search-result retention (default: 30)
--private-message-retention-days <days|forever>
                                Private-message retention (default: forever)
--room-message-retention-days <days|forever>
                                Room-message retention (default: 30)
```
<!-- sockseek-help-topic:end -->

<!-- sockseek-help-topic:start(database) -->
## Offline database maintenance

```text
sockseek database migrate      Update the offline database to the current schema
sockseek database integrity    Check an offline database for corruption
sockseek database backup       Create and verify an offline backup
sockseek database restore      Verify and restore an offline backup
--data-dir <path>               Override the configured/default data directory
--backup <path>                 Backup destination for `backup`, source for `restore`
```
<!-- sockseek-help-topic:end -->

<!-- sockseek-help-topic:start(auth) -->
## Authentication

```text
sockseek auth hash-password       Generate a web interface password hash locally
  --web-password-file <path>      Read the password from a file (default: prompt or stdin)

sockseek auth keys list           List API keys locally or on a running daemon
sockseek auth keys create <name>  Create a key and print its secret once
  --scope <scopes>                What the key may do, comma-separated (default: full)
                                    manual      search, and download picked results
                                    downloads   all downloads, history, wishlists, shares and users
                                    chat        chats, rooms and notifications
                                    lidarr      the Lidarr integration
                                    full        everything, including settings and on-complete,
                                                which can run any command on the server
sockseek auth keys revoke <id>    Revoke an API key
  --data-dir <path>               Key database directory for offline use (stop the daemon first)
```
<!-- sockseek-help-topic:end -->

<!-- sockseek-help-topic:start(user) -->
#### User Profiles
```text
sockseek user profile <username>  Show a peer's profile and sharing statistics
  --refresh                       Fetch new profile data
  --picture <mode>                Picture mode: auto|sixel|pixels|none; auto probes
                                  terminal support (default: auto)
```
<!-- These commands exist but should be tested and maybe simplified. Deliberately undocumented; do not restore help yet. -->
<!-- ```
sockseek user shares <username>   Browse/select files; remote transfer/output/profile options apply
  --refresh                       Fetch new shares instead of using a recent browse

sockseek user shares-page <browse-id>
                                  List one page of browse results
  --parent <directory-id>         List child directories (omit for roots)
  --files <directory-id>          List files instead; mutually exclusive with --parent
  --query <text>                  Filter the requested page
  --cursor <cursor>               Continue from an earlier page
  --limit <1..500>                Maximum results (default: 100)

sockseek user shares-download <browse-id>
                                  Download selections; remote transfer/output/profile options apply
  --folder <directory-id>         Select a complete public subtree; repeatable
  --file <file-id>                Select one file; repeatable
  --request-id <uuid>             Retry key for idempotent submission

sockseek user shares-cancel <browse-id>
                                  Cancel an active browse for all waiting clients
``` -->
<!-- sockseek-help-topic:end -->

<!-- sockseek-help-topic:start(chat) -->
## Private messages

```text
sockseek chat status                Show chat status
sockseek chat conversations [--unread]
                                    List private conversations
sockseek chat messages <username>   Read a conversation
sockseek chat send <username> <message>
                                    Send a private message
sockseek chat read <username> [--through <message-id>]
                                    Mark a conversation as read
sockseek chat delete <username>     Permanently delete a conversation and its messages
```
<!-- sockseek-help-topic:end -->

<!-- sockseek-help-topic:start(room) -->
## Chat rooms

```text
sockseek room available|joined      List available or joined rooms
sockseek room join <name> [--no-remember]
                                    Join a room
sockseek room leave <name>          Leave a room
sockseek room messages|members <name>
                                    List messages or members
sockseek room send <name> <message> Send a room message
sockseek room member add <name> <username>
                                    Add a private room member
```
<!-- sockseek-help-topic:end -->

## Notifications

<!-- sockseek-help-topic:start(notifications) -->
```text
sockseek notifications [--unread]   List notifications
```
<!-- sockseek-help-topic:end -->

<!-- sockseek-help-topic:start(notification) -->
```text
sockseek notification read <id|all> Mark one or all notifications as read
```
<!-- sockseek-help-topic:end -->

<!-- sockseek-help-topic:start(share) -->
## Shares

```text
sockseek share status               Show the state of the share catalog
sockseek share scan [--cancel]      Start or cancel a scan
```
<!-- sockseek-help-topic:end -->

<!-- sockseek-help-topic:start(soulseek) -->
## Soulseek session

```text
sockseek soulseek status            Show whether the daemon is logged in to Soulseek
sockseek soulseek logout            Log out and stay logged out
sockseek soulseek login             Log back in
```

While logged out, new searches and downloads wait. Transfers already in progress continue. The daemon
logs in again when it restarts.
<!-- sockseek-help-topic:end -->

<!-- sockseek-help-topic:start(settings) -->
## Settings

```text
sockseek settings                   List settings that differ from their defaults
sockseek settings --all             List every setting
sockseek settings get <name>        Show one setting and where its value comes from
sockseek settings set <name> <value>...
                                    Store a value; several values make a list
sockseek settings unset <name>      Remove the stored value
```

These are the daemon's settings. One-shot downloads read only the config file.

With `--remote` the command changes a running daemon. Without it, it edits the
stored settings in the data directory (`--data-dir`) while the daemon is stopped.
Run it as the user the daemon runs as.
<!-- sockseek-help-topic:end -->

## Transfers

<!-- sockseek-help-topic:start(transfers) -->
```text
sockseek transfers                  List transfers
  --direction upload|download       Filter by transfer direction
  --phase <phase>                   Filter by transfer phase
  --outcome <outcome>               Filter by terminal outcome
  --username <name>                 Filter by peer
  --filter <text>                   Keep transfers whose peer or path contains the text
  --include-removed                 Include transfers removed from history
  --cursor <cursor>                 Continue from an earlier page

sockseek transfers cancel --direction upload|download
  --scope all|queued|in-progress    Select transfers to cancel (default: all)
sockseek transfers remove           Remove matching transfers from history
  --direction upload|download       Filter by transfer direction
  --outcome <outcome>               Filter by terminal outcome
  --username <name>                 Filter either bulk action by peer
  --filter <text>                   Limit either bulk action to transfers whose peer or path contains the text
  --group-ref <ref>                 Limit either bulk action to a group (requires --username and --direction)
```
<!-- sockseek-help-topic:end -->

<!-- sockseek-help-topic:start(transfer) -->
```text
sockseek transfer cancel|retry|remove <id>
                                    Cancel one transfer or remove it from history
sockseek job rerun <id>             Run a job again, reading its source (link, file path) as it is now
  --exact                           Run the items saved with the job instead of reading the source
sockseek job retry-directory <id>   Download the files a folder job is still missing
sockseek job wrong <id>             Search again for a wrong download, without the peer it came from
  --delete-files                    Delete the downloaded files
  --no-search                       Do not search again: its wishlist item is removed, or excluded if
                                    it came from a playlist, file or artist
```
<!-- sockseek-help-topic:end -->

<!-- sockseek-help-topic:start(wishlist) -->
```text
sockseek wishlist list              List wishlists
sockseek wishlist create <name>     Create a wishlist that downloads what it finds and runs automatically
  --search-only                     Keep the results for you to choose from
  --manual                          Run only on request
  --no-search-on-add                Leave a new item for the next run
  --export <path>                   Keep a list file on the daemon's machine up to date with
                                    its notes and the items still wanted
  --profile <names>                 Use these profiles for its items
  <download options>                Use these download options for its items
sockseek wishlist set <wishlist>    Change a wishlist
  --name <name>                     Rename it
  --download | --search-only        Download what is found, or keep the results
  --automatic | --manual            Run by itself, or only on request
  --search-on-add | --no-search-on-add
                                    Search for a new item at once, or leave it for the next run
  --export <path> | --no-export     Export it to a file, or stop doing so
  --profile <names>                 Replace the profiles used for its items
  <download options>                Add to the download options used for its items
sockseek wishlist show <wishlist> [<item-id>]
                                    List a wishlist's items with their IDs and jobs, or the
                                    songs and albums of a playlist, file or artist in it.
                                    The wishlist's notes go to stderr
sockseek wishlist notes <wishlist>  Print a wishlist's notes
  --add <text>                      Add a line to them
  --set <text>                      Replace them
sockseek wishlist add <wishlist> <input>
                                    Add a playlist or artist link, or a list file. Any other
                                    text is searched for as typed and kept as a source
  --new-only                        Leave out what it lists now and get only
                                    what is added later, or for an artist
                                    what is released later
  --title <title> [--artist <name>] [--album <name>]
                                    Add a song
  --album <album> [--artist <name>] Add an album
  --profile <names>                 Use these profiles for the item
  <download options>                Use these download options for the item, such as
                                    --release-types, -s or -n for an artist
sockseek wishlist move <wishlist> <item-id> <wishlist>
                                    Move an item to another wishlist
sockseek wishlist remove <wishlist> <item-id>
                                    Remove an item
sockseek wishlist exclude <wishlist> <item-id>
                                    Leave out a song or album of a playlist, file or artist
sockseek wishlist include <wishlist> <item-id>
                                    Want it again
sockseek wishlist run <wishlist> [<item-id>]
                                    Search now for every item still wanted, or for one
sockseek wishlist delete <wishlist> Delete a wishlist and its items
```

A wishlist is named by its name or ID.
<!-- sockseek-help-topic:end -->
