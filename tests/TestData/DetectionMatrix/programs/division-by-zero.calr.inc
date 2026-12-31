module DivisionByZeroCases
  func DivisionInCappedLoop public (int:n) → int
    !
    let int:count = System.Math.Min(n, 1000)
    var int:result = 0
    for i from 1 to count step 1
      set result result + 100 / i
    return result
