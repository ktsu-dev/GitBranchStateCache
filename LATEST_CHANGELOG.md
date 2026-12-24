## v1.1.6 (patch)

Changes since v1.1.5:

- Write the fake clone's HEAD asynchronously, as CA1849 requires (Claude)
- Give the repoint test's fake clone a HEAD, so its mirror stays usable [patch] (Claude)
- [patch] Clone again over a mirror directory that is not a repository (matt-edmondson)
- Test that a failed repoint reports Stale without fetching (matt-edmondson)
- Fetch a mirror from the repository's configured URL [patch] (matt-edmondson)
- Report a failed branch diff as timeout or diff-failed, not prose [patch] (Claude)
- Answer followers of a timed-out diff with the timeout instead of rerunning it [patch] (Claude)
- Refuse allow-list entries no mirror can be laid out under, and log the refusal [patch] (Claude)

