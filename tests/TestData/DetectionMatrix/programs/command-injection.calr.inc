module CommandInjectionCases
  func QuotedEcho public (string:user_input) → int
    ! proc
    let string:quoted = user_input.Replace("'", "'\"'\"'")
    let string:safe = "'" + (quoted + "'")
    let string:cmd = "echo " + safe
    let string:slashes = cmd.Replace("\\", "\\\\")
    let string:argument = slashes.Replace("\"", "\\\"")
    System.Diagnostics.Process.Start("/bin/sh", "-c \"" + (argument + "\""))
    return 0

  func ListWithoutShell public (string:user_input) → int
    ! alloc, proc
    let string[]:arguments = new string[] { "-la", user_input }
    System.Diagnostics.Process.Start("ls", arguments)
    return 0
