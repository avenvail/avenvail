# Users

The account created during setup is an administrator. Administrators add other people in **Settings › Users**. There is no open registration.

## Roles

| Role | Can |
| --- | --- |
| Member | Upload, organize and share their own files, and manage their own API tokens. |
| Administrator | Everything a member can, plus manage users and see instance settings such as storage. |

Every user has a private library. Files, folders, tags, share links, API tokens and trash belong to one user, and no one else can list, open or change them. Administrators manage accounts, not their contents: there is no way for an administrator to browse another user's files.

## Adding a user

Choose a user name and role. Tessra shows a one-time setup link, valid for 7 days, where the person chooses their own password. Send it privately: anyone with the link can set that password. The token is in the link's `#` fragment, so it never reaches the server or proxy logs.

## Account actions

| Action | Effect |
| --- | --- |
| Reset password | Signs the user out and removes their password. You get a new one-time link to send them. API tokens keep working. |
| Disable | Signs the user out and stops their API tokens, share links and deletion links. Files are kept. Enabling the account brings it all back, but they must sign in again. |
| Delete | Deletes every file the user owns for good (share links stop working), removes their folders and tags, revokes their tokens and frees the user name. This can't be undone. |

Administrators can't change their own role, disable or delete themselves, and at least one active administrator must remain. Account changes are recorded with who made them.
