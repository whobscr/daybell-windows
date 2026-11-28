# Ansible deployment handoff

This directory contains an example playbook for installing or updating DayBell on Windows endpoints from a pinned GitHub Release.

## Scope and assumptions

- The target is a Windows x64 workstation and the playbook runs in that user's Windows context.
- The Ansible controller can reach the target using a configured Windows connection (WinRM or Windows OpenSSH).
- The repository is private at the time this guide was written. The playbook therefore uses a GitHub token with read-only `Contents` access to query/download release assets. Store the token in Ansible Vault or an external secret manager; never commit it.
- Pin `daybell_version` to an existing release tag without the leading `v`, e.g. `0.1.0`.
- Run the playbook as the intended interactive user, not as a service account or a different administrator account.

The playbook does not configure WinRM/SSH, create user accounts, pair the DayBell device with PersonalHub, configure Google OAuth, or validate alarm behavior.

## Requirements

Install the `ansible.windows` collection on the controller:

```sh
ansible-galaxy collection install ansible.windows
```

Configure a Windows inventory group and a supported connection method. Example inventory structure (adapt authentication to your environment):

```ini
[daybell_windows]
workstation-01

[daybell_windows:vars]
ansible_connection=psrp
ansible_psrp_protocol=https
ansible_psrp_auth=negotiate
ansible_user=DEPLOYMENT_USER
```

Do not put passwords or GitHub tokens in inventory committed to source control.

## Run

Store the GitHub token in an encrypted variable, for example `vault_daybell_github_token`, then run:

```sh
ansible-playbook -i inventory.ini ansible/install-daybell.yml \
  --limit workstation-01 \
  --extra-vars "daybell_version=0.1.0" \
  --ask-vault-pass
```

The example playbook reads the matching release asset through the GitHub API, downloads it to the target, compares the installed Inno Setup version and runs the installer silently only when the requested version differs. The installer is per-user and preserves data on uninstall/update.

For an environment where the repository is public, the token and authenticated API lookup can be replaced with the release's browser download URL. Keep version pinning and checksum verification in your deployment policy.

## Operational notes

- The playbook is intentionally version-pinned; it does not silently follow `latest`.
- A subsequent run with the same version should be idempotent.
- Updates run the installer in silent mode and retain the existing per-user install directory.
- User data remains under `%LOCALAPPDATA%\\DayBell`; this playbook does not delete it.
- Ansible success confirms installer execution, not successful PersonalHub pairing or alarm delivery.
