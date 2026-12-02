---
title: Tessra documentation
description: Everything you need to install, configure and automate your self-hosted file library.
start:
  title: Get started
  items:
    - title: Install Tessra
      description: Run the Docker image, put it behind HTTPS and create the administrator.
      icon: i-lucide-download
      to: /getting-started/installation
    - title: Configure ShareX
      description: Create a token and import a ready-made uploader config.
      icon: i-lucide-camera
      to: /getting-started/sharex
    - title: Configure storage
      description: Keep files on local disk or in an S3-compatible bucket such as R2.
      icon: i-lucide-hard-drive
      to: /self-hosting/configuration#storage
    - title: Create your first workflow
      description: Tag large images and file everything else, in a few minutes.
      icon: i-lucide-workflow
      to: /automations/first-workflow
explore:
  title: Explore Tessra
  items:
    - title: File library
      description: Fields, attachments and search.
      icon: i-lucide-folder
      to: /library/fields
    - title: Automations
      description: Workflows that process uploads and organize your library.
      icon: i-lucide-workflow
      to: /automations
    - title: AI
      description: Classify files and extract details with a model you choose.
      icon: i-lucide-sparkles
      to: /ai
    - title: Connections
      description: Webhooks, Discord and AI services, with secrets kept safe.
      icon: i-lucide-plug
      to: /connections
    - title: Self-hosting
      description: Configuration, reverse proxies, backups and troubleshooting.
      icon: i-lucide-server
      to: /self-hosting
    - title: Step reference
      description: Every trigger and step, with its settings and outputs.
      icon: i-lucide-library
      to: /reference/steps
guides:
  title: Guides
  items:
    - title: Compress and resize uploads
      description: Strip metadata, scale down and compress images before they're saved.
      to: /guides/compress-uploads
community:
  title: Community
  items:
    - label: GitHub repository
      icon: i-simple-icons-github
      to: https://github.com/BrOstro/tessra
    - label: Report a bug
      icon: i-lucide-bug
      to: https://github.com/BrOstro/tessra/issues/new
    - label: Request a feature
      icon: i-lucide-lightbulb
      to: https://github.com/BrOstro/tessra/issues/new
    - label: Writing a plugin
      icon: i-lucide-puzzle
      to: https://github.com/BrOstro/tessra/blob/main/docs/plugins.md
---
