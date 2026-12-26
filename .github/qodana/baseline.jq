# Makes the Qodana baseline (qodana.sarif.json in the repository root) from the report of a scan.
#
# To refresh the baseline:
#   1. Run the Qodana workflow on the branch: gh workflow run qodana_code_quality.yml --ref <branch>
#   2. When it's done, download the report:   gh run download <run id> -n qodana-report -D <empty directory>
#   3. Unzip qodana-report.zip there, if the download has one.
#   4. From the repository root:
#      jq --indent 1 -f .github/qodana/baseline.jq <directory>/qodana.sarif.json > qodana.sarif.json
#
# All the problems in the report become known, so check the new ones first.

.runs |= map(
  # Fixed problems stay in the report as absent
  .results |= map(select(.baselineState != "absent") | del(.baselineState, .ruleIndex))
  # Only the rules that have results: the full list is most of the report
  | ([.results[].ruleId] | unique) as $used
  | .tool.driver.rules |= map(select(.id | IN($used[])))
  # Not needed to match problems, and has the name and email of the last committer
  | del(.artifacts, .versionControlProvenance, .properties.deviceId)
  # Points to the removed artifacts
  | del(.results[] | .. | .artifactLocation? | .index?)
)
