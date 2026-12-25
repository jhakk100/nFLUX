# Local vision live check

Mac test used LM Studio localhost port 12345 with a loaded Gemma 4 E4B vision test instance named nflux-gemma-e4b-vision-test. The test uses a synthetic blue 32×32 PNG, verifies unapproved request rejection, then explicitly tests the local provider and validates the returned color. No personal image or external service. Run only with the local server/model running and after user consents to the test:

`dotnet run --project tests/Flux.Vision.Local.Check -c Release -- MODEL_ID`

The actual previously compiled linked-source harness returned Blue in 0.46 seconds, total process 0.95 seconds. That is one trivial test; it is not a general accuracy/latency benchmark.
