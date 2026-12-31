module OffByOneCases
  func SumPastEnd public (int[]:items) → int
    !
    var int:sum = 0
    for i from 0 to items.Length step 1
      set sum sum + items[i]
    return sum

  func SumMissingLast public (int[]:items) → int
    !
    var int:sum = 0
    for i from 0 to items.Length - 2 step 1
      set sum sum + items[i]
    return sum

  func LastPastEnd public (int[]:items) → int
    !
    if items.Length == 0
      return 0
    return items[items.Length]

  func CountInclusiveShort public (int:low, int:high) → int
    !
    if high < low
      return 0
    return high - low

  func SumAll public (int[]:items) → int
    !
    var int:sum = 0
    for i from 0 to items.Length - 1 step 1
      set sum sum + items[i]
    return sum

  func LastElement public (int[]:items) → int
    !
    if items.Length == 0
      return 0
    return items[items.Length - 1]

  func CountInclusive public (int:low, int:high) → int
    !
    if high < low
      return 0
    return high - low + 1

  func SumOfGaps public (int[]:items) → int
    !
    var int:sum = 0
    for i from 0 to items.Length - 2 step 1
      set sum sum + items[i + 1] - items[i]
    return sum

  func SumOneBased public (int[]:items) → int
    !
    var int:sum = 0
    for position from 1 to items.Length step 1
      set sum sum + items[position - 1]
    return sum
