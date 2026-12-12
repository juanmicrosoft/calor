---
layout: default
title: Contributing
nav_order: 6
has_children: true
permalink: /contributing/
---

# Contributing to Calor

Calor is an experiment in language design for AI agents. We welcome contributions from the community.

---

## Ways to Contribute

| Area | Description | Skill Level |
|:-----|:------------|:------------|
| **Benchmark Programs** | Add new Calor/C# program pairs | Beginner |
| **Documentation** | Improve docs, add examples | Beginner |
| **Bug Reports** | Report compiler issues | Beginner |
| **Metric Refinements** | Improve evaluation metrics | Intermediate |
| **Parser Improvements** | Fix or extend Calor parsing | Intermediate |
| **Code Generation** | Improve C# output quality | Advanced |
| **New Features** | Add language features | Advanced |

---

## Getting Started

1. **Fork the repository** on GitHub
2. **Clone your fork** locally
3. **Set up the development environment** (see [Development Setup](/calor/contributing/development-setup/))
4. **Make your changes** on a feature branch
5. **Run tests** to ensure nothing is broken
6. **Submit a pull request**

---

## Contribution Guidelines

### Code Style

- Follow existing code patterns
- Use meaningful names
- Add comments for complex logic
- Keep functions focused

### Commits

- Write clear commit messages
- One logical change per commit
- Reference issues when applicable

### Pull Requests

- Describe what the PR does
- Include test coverage for new features
- Update documentation if needed

---

## Priority Areas

We're especially interested in contributions to:

### 1. Benchmark Corpus

The evaluation framework needs more programs:
- Different problem domains
- Varying complexity levels
- Edge cases for metrics

See [Adding Benchmarks](/calor/contributing/adding-benchmarks/).

### 2. Documentation

- More code examples (see [Public Calor](/calor/contributing/public-calor/) for the conditions every published example meets)
- Tutorial content
- API documentation

### 3. Parser Edge Cases

The Calor parser needs testing with:
- Complex nested structures
- Edge case syntax
- Error recovery scenarios

---

## Quick Links

- [Development Setup](/calor/contributing/development-setup/) - Set up your environment
- [Adding Benchmarks](/calor/contributing/adding-benchmarks/) - Add evaluation programs
- [Public Calor](/calor/contributing/public-calor/) - Which Calor source the project publishes
- [GitHub Repository](https://github.com/juanmicrosoft/calor) - Source code
- [Issues](https://github.com/juanmicrosoft/calor/issues) - Bug reports and feature requests

---

## Questions?

Open an issue on GitHub if you have questions about contributing.
