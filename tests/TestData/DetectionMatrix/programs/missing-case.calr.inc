module MissingCaseCases
  enum Signal
    Red
    Amber
    Green

  func LabelWithoutGreen public (Signal:signal) → string
    !
    return match signal
      case Signal.Red → "stop"
      case Signal.Amber → "wait"

  func DelayWithoutDefault public (Signal:signal) → int
    !
    var int:seconds = 0
    match signal
      case Signal.Red
        set seconds 30
      case Signal.Amber
        set seconds 5
    return seconds

  func SignWithoutZero public (int:value) → int
    !
    return match value
      case < 0 → -1
      case > 0 → 1

  func GateWithoutClosed public (bool:open) → string
    !
    return match open
      case true → "open"

  func Label public (Signal:signal) → string
    !
    return match signal
      case Signal.Red → "stop"
      case Signal.Amber → "wait"
      case Signal.Green → "go"
      case _ → "unknown"

  func Delay public (Signal:signal) → int
    !
    var int:seconds = 0
    match signal
      case Signal.Red
        set seconds 30
      case Signal.Amber
        set seconds 5
      case _
        set seconds 1
    return seconds

  func Sign public (int:value) → int
    !
    return match value
      case < 0 → -1
      case > 0 → 1
      case _ → 0

  func Gate public (bool:open) → string
    !
    return match open
      case true → "open"
      case false → "closed"

  func Fee public (Signal:signal) → int
    !
    if signal == Signal.Red
      return 100
    else if signal == Signal.Amber
      return 50
    else
      return 0
