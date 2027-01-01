# Releasing PackIt

For whoever maintains PackIt. Users do not need this page.

## Make a release

1. Raise `Version` in `src/PackIt/PackIt.csproj` in a pull request, and merge it into `main`.
2. Tag the newest commit of `main` on GitHub and push the tag. For version 1.2.0: `git fetch origin`, `git tag v1.2.0 origin/main` and
   `git push origin v1.2.0`. Without `origin/main`, git would tag whatever is open on your own computer.
3. GitHub tests, builds and prepares the release, for Intel and AMD processors and for ARM PCs. If signing is set up, approve the signing request at SignPath; GitHub waits up
   to five hours for that.
4. Open the draft under **Releases**, check the text and the files, and choose **Publish release**.

PackIt tells its users about a new version once the release is published and marked as the latest. The tag has to be `v` and the
version number.

## Set up signing, once

Without a signature Windows warns people about the setup file. With one, the warning goes away only after enough people have
downloaded PackIt: that reputation belongs to the signature, so it carries over to later versions.

[SignPath Foundation](https://signpath.org) signs open-source programs for free. Its name is then shown as the publisher.

1. Switch on two-factor authentication for your GitHub account. SignPath requires it.
2. Apply at [signpath.org/apply](https://signpath.org/apply). They decide whether PackIt is known well enough.
3. Once accepted, add the project `PackIt` at SignPath with the signing policy `release-signing`, and link it to GitHub.com as a trusted
   build system. The artifact is a zip with `PackIt.exe` and `PackIt-arm64.exe` in it; require the product
   name `PackIt` for both.
4. On GitHub, under **Settings > Secrets and variables > Actions**, add the variable `SIGNPATH_ORGANIZATION_ID` and the secret
   `SIGNPATH_API_TOKEN`. From then on, every release is signed.
5. Replace the text under "Code signing policy" in `README.md`. It must have this line, with links to signpath.io and signpath.org:
   "Free code signing provided by SignPath.io, certificate by SignPath Foundation".
