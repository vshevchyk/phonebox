# GitLab panel

The local PhoneBox extension adds a **GitLab** page template for `gitlab.indeema.com`. It reuses PhoneBox's
Custom HTML widget, so no Android app rebuild is needed.

## Setup

1. Authenticate `glab` on this computer for `gitlab.indeema.com`, using your organization's approved sign-in method:
   `glab auth login --hostname gitlab.indeema.com --web`. If using a personal access token, prefer the `read_api`
   scope. Keep the token in `glab`'s credential store; never paste it into PhoneBox settings or the widget HTML.
2. In PhoneBox settings, add a page from the **GitLab** template. Its Custom HTML widget has **Fetch GitLab data for
   this widget** enabled.
3. Keep the page enabled to receive updates. The agent reports an explicit sign-in/access/connection error if it
   cannot read the GitLab API.

## Data and limits

The agent runs only GET requests, every three minutes, and only while an enabled page has an opted-in Custom HTML
widget. It first lists projects where the authenticated account is a member (`membership=true`), following every
page of results. To avoid a separate request for each of potentially hundreds of projects, it reads the recent
account-visible merge-request and issue pages locally, then filters them by project ID before building the phone
snapshot. The phone receives no items from projects where the account is not a member. Pending to-dos are likewise
filtered to member-project IDs. Pipelines come from GitLab's recent pipelines for the authenticated user and are
filtered to member-project IDs; this endpoint provides at most 100 recent pipelines per refresh. Merge requests,
issues, and to-dos are scanned up to five pages of 100 items each. The phone receives at most eight most-recent
items in each category.

The phone receives project names, titles, item numbers, authors, draft status, pipeline refs/statuses, and to-do
actions/titles. Descriptions, web links, and credentials are not included. The widget uses `textContent` to render
GitLab-provided strings and makes no network requests itself.

Disable **Fetch GitLab data for this widget** or remove the widget to stop polling and clear the GitLab snapshot.
GitHub polling is also limited to enabled pages that contain a GitHub widget.
