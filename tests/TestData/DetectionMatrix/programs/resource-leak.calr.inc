module ResourceLeakCases
  func FirstLineNeverClosed public (string:path) → string?
    ! alloc, fs:r
    let System.IO.StreamReader:reader = new System.IO.StreamReader(path)
    return reader.ReadLine()

  func FindLineLeavingEarly public (string:path, string:key) → string
    ! alloc, fs:r
    let System.IO.StreamReader:reader = new System.IO.StreamReader(path)
    var string?:line = reader.ReadLine()
    while line != null
      if line.StartsWith(key)
        return line
      set line reader.ReadLine()
    reader.Dispose()
    return ""

  func ParseNumberUnprotected public (string:path) → int
    ! alloc, fs:r
    let System.IO.StreamReader:reader = new System.IO.StreamReader(path)
    let int:value = int.Parse(reader.ReadToEnd())
    reader.Dispose()
    return value

  func WholeTextNeverClosed public (string:path) → string
    ! alloc, fs:r
    let System.IO.StreamReader:reader = System.IO.File.OpenText(path)
    return reader.ReadToEnd()

  func FirstLine public (string:path) → string?
    ! alloc, fs:r
    using System.IO.StreamReader:reader = new System.IO.StreamReader(path)
      return reader.ReadLine()

  func FindLine public (string:path, string:key) → string
    ! alloc, fs:r
    using System.IO.StreamReader:reader = new System.IO.StreamReader(path)
      var string?:line = reader.ReadLine()
      while line != null
        if line.StartsWith(key)
          return line
        set line reader.ReadLine()
    return ""

  func ParseNumber public (string:path) → int
    ! alloc, fs:r
    let System.IO.StreamReader:reader = new System.IO.StreamReader(path)
    try
      return int.Parse(reader.ReadToEnd())
    finally
      reader.Dispose()

  func WholeText public (string:path) → string
    ! alloc, fs:r
    using System.IO.StreamReader:reader = System.IO.File.OpenText(path)
      return reader.ReadToEnd()

  func ReadWhole public (string:path) → string
    ! fs:r
    return System.IO.File.ReadAllText(path)
